using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Noctis.Helpers;
using Noctis.Models;

namespace Noctis.Services;

/// <summary>
/// The cover of a song the story shows but the library no longer holds (owner 12-20: "make sure
/// the artworks show"; in his history the year's first song and its two most played songs were
/// of an artist he had removed, so their boxes were empty). A play keeps only the song's title
/// and artist, so the cover is looked up by those two in Apple's public iTunes Search (the
/// service the app's artwork choosers use) and kept under the data folder's cache: the next
/// story finds it on disk. <see cref="Cached"/> is the builder's lookup (disk only, never the
/// network) and notes what it could not give; <see cref="FetchMissingAsync"/> fetches those,
/// inside a time budget, and the story is then built once more.
/// </summary>
public sealed class RecapCoverLookup
{
    /// <summary>The picture asked for (Apple serves any box; the slides draw up to ~480 px).</summary>
    public const int Side = 600;
    /// <summary>At most this many songs are looked up for one story.</summary>
    public const int MaxLookups = 16;
    /// <summary>A song Apple did not have is not asked about again for this long.</summary>
    public static readonly TimeSpan MissKeptFor = TimeSpan.FromDays(7);
    private const int Parallel = 4;
    private const long MaxJsonBytes = 512 * 1024;
    private const long MaxCoverBytes = 6L * 1024 * 1024;

    private readonly string _folder;
    private readonly Func<string, long, CancellationToken, Task<byte[]?>> _get;
    private readonly Func<DateTime> _utcNow;
    private readonly ConcurrentDictionary<string, (string Artist, string Title)> _missing = new(StringComparer.Ordinal);

    /// <param name="folder">Where the covers are kept (made when the first one is saved).</param>
    /// <param name="get">The bytes at a URL, at most the given size; null on any failure.</param>
    public RecapCoverLookup(string folder, Func<string, long, CancellationToken, Task<byte[]?>> get, Func<DateTime>? utcNow = null)
    {
        _folder = folder;
        _get = get;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    /// <summary>The app's lookup (null where there is no app: tests).</summary>
    public static RecapCoverLookup? ForApp()
    {
        try
        {
            var services = App.Services;
            var itunes = services?.GetService<ITunesArtworkService>();
            var persistence = services?.GetService<IPersistenceService>();
            if (itunes == null || persistence == null) return null;
            return new RecapCoverLookup(Path.Combine(persistence.DataDirectory, "cache", "recap_covers"),
                (url, max, ct) => itunes.DownloadAsync(url, ct, max));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Songs <see cref="Cached"/> was asked for and has no picture of.</summary>
    public int MissingCount => _missing.Count;

    internal static string Key(string artist, string title)
    {
        var text = Fold(Track.GetPrimaryArtist(artist)) + "\u001f" + Fold(title);
        return Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    }

    private static string Fold(string? value) => (value ?? string.Empty).Trim().ToLowerInvariant();

    private string CoverPath(string key) => Path.Combine(_folder, key + ".jpg");
    private string MissPath(string key) => Path.Combine(_folder, key + ".none");

    /// <summary>
    /// The saved cover of <paramref name="title"/> by <paramref name="artist"/>, or null (and the
    /// song is noted for <see cref="FetchMissingAsync"/>). Disk only; call off the UI thread.
    /// </summary>
    public string? Cached(string artist, string title)
    {
        if (string.IsNullOrWhiteSpace(artist) || string.IsNullOrWhiteSpace(title)) return null;
        var key = Key(artist, title);
        try
        {
            var path = CoverPath(key);
            if (File.Exists(path)) return path;
        }
        catch
        {
            return null;
        }
        _missing.TryAdd(key, (artist, title));
        return null;
    }

    /// <summary>
    /// Looks up the songs <see cref="Cached"/> missed (not those Apple did not have lately) and
    /// saves what it finds. Gives up when <paramref name="budget"/> is over: whatever came in
    /// time is on disk. Returns how many covers were saved. Never throws.
    /// </summary>
    public async Task<int> FetchMissingAsync(TimeSpan budget, CancellationToken ct = default)
    {
        var todo = new List<(string Key, string Artist, string Title)>();
        foreach (var (key, song) in _missing)
        {
            if (todo.Count >= MaxLookups) break;
            if (!MissedLately(key)) todo.Add((key, song.Artist, song.Title));
        }
        _missing.Clear();
        if (todo.Count == 0) return 0;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(budget);
        var saved = 0;
        using var gate = new SemaphoreSlim(Parallel);
        var work = todo.Select(async song =>
        {
            try
            {
                await gate.WaitAsync(timeout.Token).ConfigureAwait(false);
                try
                {
                    if (await FetchOneAsync(song.Key, song.Artist, song.Title, timeout.Token).ConfigureAwait(false))
                        Interlocked.Increment(ref saved);
                }
                finally
                {
                    gate.Release();
                }
            }
            catch
            {
                // Out of time, no network, an odd answer: this song keeps its stand-in.
            }
        }).ToList();
        try { await Task.WhenAll(work).ConfigureAwait(false); }
        catch { /* each task swallows its own */ }
        return saved;
    }

    private bool MissedLately(string key)
    {
        try
        {
            var miss = new FileInfo(MissPath(key));
            return miss.Exists && _utcNow() - miss.LastWriteTimeUtc < MissKeptFor;
        }
        catch
        {
            return false;
        }
    }

    private async Task<bool> FetchOneAsync(string key, string artist, string title, CancellationToken ct)
    {
        var json = await _get(SearchUrl(artist, title), MaxJsonBytes, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (json == null) return false; // no answer: not a miss, ask again next time
        var url = PickArtworkUrl(Encoding.UTF8.GetString(json), artist, title);
        if (url == null)
        {
            Directory.CreateDirectory(_folder);
            File.WriteAllBytes(MissPath(key), Array.Empty<byte>());
            File.SetLastWriteTimeUtc(MissPath(key), _utcNow());
            return false;
        }
        var bytes = await _get(url, MaxCoverBytes, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (bytes == null || !LooksLikePicture(bytes)) return false;
        Directory.CreateDirectory(_folder);
        AtomicFileWriter.WriteAllBytes(CoverPath(key), bytes);
        try { File.Delete(MissPath(key)); } catch { }
        return true;
    }

    internal static string SearchUrl(string artist, string title) =>
        "https://itunes.apple.com/search?media=music&entity=song&limit=10&term="
        + Uri.EscapeDataString((FirstArtist(artist) + " " + BareTitle(title)).Trim());

    /// <summary>The first name of a credit, for the search term only (every word of the term must
    /// match, and Apple files a song under its first artist): "404vincent &amp; Rozei" asks for
    /// "404vincent". A band with such a word in its name still finds its songs by the first part.</summary>
    internal static string FirstArtist(string artist)
    {
        var a = Track.GetPrimaryArtist(artist).Trim();
        foreach (var sep in new[] { " & ", ", ", " x ", " X ", " feat. ", " feat ", " ft. ", " with " })
        {
            var cut = a.IndexOf(sep, StringComparison.Ordinal);
            if (cut > 0) a = a[..cut].Trim();
        }
        return a;
    }

    /// <summary>The title without a trailing "(feat. ...)" / "[...]" part: Apple often files the
    /// guests in the artist, and every word of the term must match.</summary>
    internal static string BareTitle(string title)
    {
        var t = (title ?? string.Empty).Trim();
        var cut = t.IndexOfAny(new[] { '(', '[' });
        return cut > 0 ? t[..cut].Trim() : t;
    }

    /// <summary>
    /// The artwork of the first song in Apple's answer that is this song: the same title (the
    /// part before any bracket, letters and digits only) by this artist (either name holds the
    /// other). Null when none is. The address is Apple's own, with the box changed to
    /// <see cref="Side"/>; anything not on Apple's picture hosts is refused.
    /// </summary>
    internal static string? PickArtworkUrl(string json, string artist, string title)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
                return null;
            var wantTitle = Squash(BareTitle(title));
            var wantArtist = Squash(Track.GetPrimaryArtist(artist));
            if (wantTitle.Length == 0 || wantArtist.Length == 0) return null;
            foreach (var item in results.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var name = Text(item, "trackName");
                var by = Text(item, "artistName");
                var art = Text(item, "artworkUrl100");
                if (name == null || by == null || art == null) continue;
                if (Squash(BareTitle(name)) != wantTitle) continue;
                var gotArtist = Squash(by);
                if (!gotArtist.Contains(wantArtist, StringComparison.Ordinal) && !wantArtist.Contains(gotArtist, StringComparison.Ordinal))
                    continue;
                if (!Uri.TryCreate(art, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
                    || !uri.Host.EndsWith(".mzstatic.com", StringComparison.OrdinalIgnoreCase))
                    continue;
                var slash = art.LastIndexOf('/');
                if (slash < 0) continue;
                // ".../100x100bb.jpg": the last segment names the box.
                return art[..(slash + 1)] + $"{Side}x{Side}bb.jpg";
            }
        }
        catch (JsonException)
        {
        }
        return null;
    }

    private static string? Text(JsonElement item, string name) =>
        item.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string Squash(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var ch in value)
            if (char.IsLetterOrDigit(ch)) sb.Append(char.ToLowerInvariant(ch));
        return sb.ToString();
    }

    private static bool LooksLikePicture(byte[] b) =>
        b.Length > 256 && ((b[0] == 0xFF && b[1] == 0xD8) || (b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47));
}
