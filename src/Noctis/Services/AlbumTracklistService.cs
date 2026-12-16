using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Noctis.Services;

/// <summary>
/// Discord 12-15 (Otter): the track lists of an album's releases on Deezer, for the album
/// page's "N more songs on this album" line (<see cref="AlbumGapMatcher"/> compares them).
/// The releases come from the artist's list the Not in Library tab uses
/// (<see cref="ArtistDiscographyService"/>: same account pick, same pinned account, same
/// 30-day cache): those whose title is this album's (<see cref="DiscographyMatcher.Key"/>),
/// albums and EPs only, at most <see cref="MaxReleases"/>, then <c>/album/{id}/tracks</c> for
/// each. Kept per album under <c>artist_info/</c> (Reset Everything clears it) for 30 days, 3
/// for a miss. Nothing is asked for while <c>allowNetwork</c> is false (Deezer switched off):
/// what is cached is used, else nothing. Never throws but for cancellation; a failure is
/// never cached.
/// </summary>
public sealed class AlbumTracklistService
{
    private const string DeezerAlbumUrl = "https://api.deezer.com/album/";
    /// <summary>Standard, deluxe, explicit, clean, anniversary: rarely more of one album.</summary>
    internal const int MaxReleases = 6;
    private const int RequestPacingMs = 120;
    private static readonly TimeSpan HitTtl = TimeSpan.FromDays(30);
    private static readonly TimeSpan MissTtl = TimeSpan.FromDays(3);
    /// <summary>Bumped when the way releases are picked or read changes.</summary>
    internal const int ReaderVersion = 1;

    private readonly HttpClient _http;
    private readonly ArtistDiscographyService _discography;
    private readonly string _cacheDir;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public AlbumTracklistService(HttpClient http, IPersistenceService persistence, ArtistDiscographyService discography)
    {
        _http = http;
        _discography = discography;
        _cacheDir = Path.Combine(persistence.DataDirectory, "artist_info");
    }

    /// <summary>How many requests went out (tests).</summary>
    internal int Requests;

    internal string CachePath(Guid albumId) => Path.Combine(_cacheDir, $"{albumId}.tracklists.json");

    /// <summary>The album's releases on Deezer with their songs. <paramref name="artistId"/> and
    /// <paramref name="artistName"/> are the library artist the album is by (the discography's
    /// cache key and search name); <paramref name="pinnedDeezerId"/> the account the user picked.</summary>
    public async Task<AlbumTracklists> GetAsync(Guid albumId, Guid artistId, string artistName, long? pinnedDeezerId,
        string albumTitle, bool allowNetwork, CancellationToken ct = default)
    {
        var albumKey = DiscographyMatcher.Key(albumTitle);
        if (albumKey.Length == 0 || !ArtistDiscographyService.IsLookupName(artistName))
            return AlbumTracklists.None;

        var path = CachePath(albumId);
        var cached = ReadCache(path);
        var same = cached != null && cached.AlbumKey == albumKey && cached.PinnedDeezerId == pinnedDeezerId
                   && cached.Reader == ReaderVersion;
        if (same && !IsStale(cached!)) return new AlbumTracklists(cached!.Releases.Select(ToRelease).ToList(), false);
        if (!allowNetwork)
            return same ? new AlbumTracklists(cached!.Releases.Select(ToRelease).ToList(), false) : AlbumTracklists.None;

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var discography = await _discography.GetAsync(artistId, artistName, pinnedDeezerId, ct).ConfigureAwait(false);
            if (discography.Failed) return Fallback(same ? cached : null);
            var picked = discography.Releases
                .Where(r => r.Kind is "album" or "ep" && DiscographyMatcher.Key(r.Title) == albumKey)
                .Take(MaxReleases)
                .ToList();
            var entries = new List<CachedRelease>();
            foreach (var r in picked)
            {
                if (entries.Count > 0) await Task.Delay(RequestPacingMs, ct).ConfigureAwait(false);
                Interlocked.Increment(ref Requests);
                var json = await GetTextAsync($"{DeezerAlbumUrl}{r.DeezerId}/tracks?limit=300", ct).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                ArtistDiscographyService.ThrowIfDeezerError(doc.RootElement);
                entries.Add(new CachedRelease
                {
                    Id = r.DeezerId, Title = r.Title, Kind = r.Kind, Explicit = r.Explicit, CoverUrl = r.CoverUrl,
                    Songs = ParseTracks(doc.RootElement),
                });
            }
            WriteCache(path, new AlbumTracklistsCache
            {
                Releases = entries, FetchedAtUtc = DateTime.UtcNow, AlbumKey = albumKey,
                PinnedDeezerId = pinnedDeezerId, Reader = ReaderVersion,
            });
            return new AlbumTracklists(entries.Select(ToRelease).ToList(), false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            DebugLogger.Warn(DebugLogger.Category.UI, "Album.Tracklists", ex.Message);
            return Fallback(same ? cached : null);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Offline: a stale list of the same album beats nothing.</summary>
    private static AlbumTracklists Fallback(AlbumTracklistsCache? stale)
        => stale != null
            ? new AlbumTracklists(stale.Releases.Select(ToRelease).ToList(), false)
            : new AlbumTracklists(Array.Empty<AlbumGapMatcher.Release>(), true);

    private async Task<string> GetTextAsync(string url, CancellationToken ct)
    {
        using var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        HttpSafety.EnsureSuccess(resp);
        return await HttpSafety.ReadStringBoundedAsync(resp.Content, ct: ct).ConfigureAwait(false);
    }

    private static bool IsStale(AlbumTracklistsCache c)
        => DateTime.UtcNow - c.FetchedAtUtc > (c.Releases.Count > 0 ? HitTtl : MissTtl);

    private static AlbumTracklistsCache? ReadCache(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            return JsonSerializer.Deserialize<AlbumTracklistsCache>(File.ReadAllText(path));
        }
        catch { return null; }
    }

    private static void WriteCache(string path, AlbumTracklistsCache entry)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(entry));
            File.Move(tmp, path, overwrite: true);
        }
        catch { }
    }

    private static AlbumGapMatcher.Release ToRelease(CachedRelease r) => new(
        r.Id, r.Title, r.Kind, r.Explicit, r.CoverUrl,
        r.Songs.Select(s => new AlbumGapMatcher.ReleaseSong(s.Title, s.Position, s.Disc, TimeSpan.FromSeconds(s.Seconds), s.Explicit)).ToList());

    /// <summary>One <c>/album/{id}/tracks</c> page: title, place, disc, length, explicit.
    /// Entries without a title are skipped; a missing disc reads as 1.</summary>
    internal static List<CachedSong> ParseTracks(JsonElement root)
    {
        var list = new List<CachedSong>();
        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) return list;
        foreach (var t in data.EnumerateArray())
        {
            if (t.ValueKind != JsonValueKind.Object) continue;
            var title = t.TryGetProperty("title", out var tn) && tn.ValueKind == JsonValueKind.String ? (tn.GetString() ?? "").Trim() : "";
            if (title.Length == 0) continue;
            list.Add(new CachedSong
            {
                Title = title,
                Position = Int(t, "track_position"),
                Disc = Math.Max(1, Int(t, "disk_number")),
                Seconds = Math.Max(0, Int(t, "duration")),
                Explicit = t.TryGetProperty("explicit_lyrics", out var e) && e.ValueKind == JsonValueKind.True,
            });
        }
        return list;
    }

    private static int Int(JsonElement el, string name)
        => el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : 0;

    // ── Cache shapes (round-trip through System.Text.Json) ──

    public sealed class AlbumTracklistsCache
    {
        public List<CachedRelease> Releases { get; set; } = new();
        public DateTime FetchedAtUtc { get; set; }
        public string AlbumKey { get; set; } = "";
        public long? PinnedDeezerId { get; set; }
        public int Reader { get; set; }
    }

    public sealed class CachedRelease
    {
        public long Id { get; set; }
        public string Title { get; set; } = "";
        public string Kind { get; set; } = "album";
        public bool Explicit { get; set; }
        public string CoverUrl { get; set; } = "";
        public List<CachedSong> Songs { get; set; } = new();
    }

    public sealed class CachedSong
    {
        public string Title { get; set; } = "";
        public int Position { get; set; }
        public int Disc { get; set; } = 1;
        public int Seconds { get; set; }
        public bool Explicit { get; set; }
    }
}

/// <summary>An album's releases on Deezer with their songs; <see cref="Failed"/> when they
/// could not be loaded (offline, nothing cached).</summary>
public sealed record AlbumTracklists(IReadOnlyList<AlbumGapMatcher.Release> Releases, bool Failed)
{
    public static readonly AlbumTracklists None = new(Array.Empty<AlbumGapMatcher.Release>(), false);
}
