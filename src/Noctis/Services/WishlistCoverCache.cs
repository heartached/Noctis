using System.Net.Http;
using System.Security.Cryptography;
using System.Text;

namespace Noctis.Services;

/// <summary>
/// GitHub #279: the Wishlist rows' small covers (about 250 px, from the web address the artist
/// page stored with the entry). Each is downloaded once, only while the Wishlist page is open,
/// one at a time and paced like the similar artists' portraits, capped in size and checked to be
/// a picture, then kept in artwork/wishlist/ (emptied by Clear Artwork Cache and Reset Everything,
/// and per entry when it leaves the Wishlist) and shown through the shared cover cache
/// (CachedImage), so a second visit downloads nothing.
/// </summary>
public sealed class WishlistCoverCache
{
    private const long MaxImageBytes = 2 * 1024 * 1024;
    private const int RequestPacingMs = 120;

    private readonly HttpClient _http;
    private readonly string _dir;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public WishlistCoverCache(HttpClient http, string dir)
    {
        _http = http;
        _dir = dir;
    }

    /// <summary>Only Deezer's picture servers over https are fetched, the one place the artist
    /// page takes a cover from (a hand-edited or handed-over wishlist.json can hold anything).</summary>
    public static bool IsFetchable(string? url) => ArtistDiscographyService.IsCoverUrl(url);

    /// <summary>Where the cover of <paramref name="url"/> is kept (a hash of the address).</summary>
    internal string PathFor(string url) =>
        Path.Combine(_dir, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url)), 0, 16).ToLowerInvariant() + ".jpg");

    /// <summary>The kept cover, or null when there is none yet.</summary>
    public string? CachedPath(string? url)
    {
        if (!IsFetchable(url)) return null;
        var path = PathFor(url!);
        return File.Exists(path) ? path : null;
    }

    /// <summary>Downloads the cover unless it is kept already; its path, or null (offline, not a
    /// picture, too large, not https). Throws only when cancelled.</summary>
    public async Task<string?> FetchAsync(string url, CancellationToken ct)
    {
        if (!IsFetchable(url)) return null;
        var path = PathFor(url);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (File.Exists(path)) return path;
            await Task.Delay(RequestPacingMs, ct).ConfigureAwait(false);
            using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            var bytes = await HttpSafety.ReadBytesBoundedAsync(response.Content, MaxImageBytes, ct).ConfigureAwait(false);
            if (bytes.Length == 0 || !HttpSafety.LooksLikeImage(bytes)) return null;
            Directory.CreateDirectory(_dir);
            var tmp = path + ".tmp";
            await File.WriteAllBytesAsync(tmp, bytes, ct).ConfigureAwait(false);
            File.Move(tmp, path, overwrite: true);
            return path;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Wishlist] Cover download failed: {ex.Message}");
            return null;
        }
        finally { _gate.Release(); }
    }

    /// <summary>Deletes the kept cover of an entry that left the Wishlist.</summary>
    public void Forget(string? url)
    {
        if (!IsFetchable(url)) return;
        try { File.Delete(PathFor(url!)); }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[Wishlist] Cover delete failed: {ex.Message}"); }
    }
}
