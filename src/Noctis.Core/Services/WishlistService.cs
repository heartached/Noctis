using System.Text.Json;

namespace Noctis.Services;

/// <summary>
/// The Wishlist (GitHub #279): releases the user does not own yet and wants to remember,
/// added from an artist page's "not in your library" releases (GitHub #277). Stored as a
/// small list in wishlist.json under the data root; nothing is downloaded, nothing is played.
/// One entry per artist + title (case-insensitive), newest first. Songs (Kind "song", added
/// from an album page's songs the library lacks, Discord 12-15) are kept apart from releases:
/// one per artist + title + album, so the song "Thriller" and the album "Thriller" are two.
/// </summary>
public class WishlistService
{
    private readonly string _filePath;
    private readonly List<WishlistItem> _items;
    private readonly object _gate = new();

    /// <summary>Raised after an add, a remove or a clear (on the caller's thread).</summary>
    public event EventHandler? Changed;

    public WishlistService()
        : this(Path.Combine(Helpers.AppPaths.DataRoot, "wishlist.json"))
    {
    }

    public WishlistService(string filePath)
    {
        _filePath = filePath;
        _items = Load(filePath);
    }

    /// <summary>Reads the list: entries without a title and repeats dropped, missing text read as
    /// empty. A file that does not parse is renamed aside (wishlist.json.corrupt-…, as the library
    /// does), so the next add can't overwrite the user's list with an empty one.</summary>
    private static List<WishlistItem> Load(string path)
    {
        try
        {
            if (!File.Exists(path)) return new List<WishlistItem>();
            List<WishlistItem?>? items;
            try { items = JsonSerializer.Deserialize<List<WishlistItem?>>(File.ReadAllText(path)); }
            catch (JsonException ex)
            {
                System.Diagnostics.Debug.WriteLine($"[Wishlist] Damaged file kept aside: {ex.Message}");
                File.Move(path, $"{path}.corrupt-{DateTime.Now:yyyyMMdd-HHmmss}", overwrite: true);
                return new List<WishlistItem>();
            }
            var result = new List<WishlistItem>();
            foreach (var item in items ?? new List<WishlistItem?>())
            {
                if (item == null || string.IsNullOrWhiteSpace(item.Title)) continue;
                Normalize(item);
                if (IndexOf(result, item.Artist, item.Title, SongAlbumOf(item)) < 0) result.Add(item);
            }
            return result;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Wishlist] Load failed: {ex.Message}");
        }
        return new List<WishlistItem>();
    }

    /// <summary>Null text (a hand-edited file, a caller that left a field unset) reads as empty,
    /// so matching and the page never meet a null.</summary>
    private static void Normalize(WishlistItem item)
    {
        item.Kind = string.IsNullOrWhiteSpace(item.Kind) ? "album" : item.Kind;
        item.Artist ??= "";
        item.Title ??= "";
        item.ReleaseDate ??= "";
        item.CoverUrl ??= "";
        item.Album ??= "";
    }

    /// <summary>The album that tells a song entry apart; null for a release.</summary>
    private static string? SongAlbumOf(WishlistItem item) => item.IsSong ? item.Album : null;

    /// <summary>A copy of the list, newest first.</summary>
    public IReadOnlyList<WishlistItem> Items
    {
        get { lock (_gate) return _items.ToList(); }
    }

    public int Count
    {
        get { lock (_gate) return _items.Count; }
    }

    /// <summary>The release (album, single or EP) is on the list.</summary>
    public bool Contains(string? artist, string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return false;
        lock (_gate) return IndexOf(artist, title) >= 0;
    }

    /// <summary>The song of <paramref name="album"/> is on the list.</summary>
    public bool ContainsSong(string? artist, string? title, string? album)
    {
        if (string.IsNullOrWhiteSpace(title)) return false;
        lock (_gate) return IndexOf(_items, artist, title, album ?? string.Empty) >= 0;
    }

    /// <summary>Adds the release at the top; false when it is already there or has no title.</summary>
    public bool Add(WishlistItem item)
    {
        if (item == null || string.IsNullOrWhiteSpace(item.Title)) return false;
        lock (_gate)
        {
            Normalize(item);
            if (IndexOf(_items, item.Artist, item.Title, SongAlbumOf(item)) >= 0) return false;
            if (item.AddedAtUtc == default) item.AddedAtUtc = DateTime.UtcNow;
            _items.Insert(0, item);
            Save();
        }
        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    /// <summary>Takes the release off the list.</summary>
    public bool Remove(string? artist, string? title) => RemoveAt(artist, title, null);

    /// <summary>Takes the song of <paramref name="album"/> off the list.</summary>
    public bool RemoveSong(string? artist, string? title, string? album) => RemoveAt(artist, title, album ?? string.Empty);

    /// <summary>Takes <paramref name="item"/>'s entry off the list (a release or a song).</summary>
    public bool Remove(WishlistItem item) => RemoveAt(item.Artist, item.Title, SongAlbumOf(item));

    private bool RemoveAt(string? artist, string? title, string? songAlbum)
    {
        if (string.IsNullOrWhiteSpace(title)) return false;
        lock (_gate)
        {
            var index = IndexOf(_items, artist, title, songAlbum);
            if (index < 0) return false;
            _items.RemoveAt(index);
            Save();
        }
        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    /// <summary>Forgets every entry and deletes the file (Settings › Reset Everything).</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _items.Clear();
            try { File.Delete(_filePath); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[Wishlist] Clear failed: {ex.Message}"); }
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Called under <see cref="_gate"/>: the release's entry.</summary>
    private int IndexOf(string? artist, string? title) => IndexOf(_items, artist, title, null);

    /// <summary><paramref name="songAlbum"/> null: a release (album, single, EP); else a song
    /// of that album.</summary>
    private static int IndexOf(List<WishlistItem> items, string? artist, string? title, string? songAlbum)
    {
        var a = (artist ?? string.Empty).Trim();
        var t = (title ?? string.Empty).Trim();
        var al = songAlbum?.Trim();
        return items.FindIndex(i =>
            string.Equals(i.Title.Trim(), t, StringComparison.OrdinalIgnoreCase)
            && string.Equals(i.Artist.Trim(), a, StringComparison.OrdinalIgnoreCase)
            && (al == null
                ? !i.IsSong
                : i.IsSong && string.Equals(i.Album.Trim(), al, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>Called under <see cref="_gate"/>. Write-to-temp + move so a crash
    /// mid-write can't truncate the list.</summary>
    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_filePath)!);
            var tmp = _filePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_items));
            File.Move(tmp, _filePath, overwrite: true);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Wishlist] Save failed: {ex.Message}");
        }
    }
}

/// <summary>One wished release (round-trips through System.Text.Json).</summary>
public sealed class WishlistItem
{
    /// <summary>"album", "single" or "ep" (Deezer's record_type), or "song" (one song of
    /// <see cref="Album"/>); anything else reads as album.</summary>
    public string Kind { get; set; } = "album";
    public string Artist { get; set; } = "";
    public string Title { get; set; } = "";
    /// <summary>Release date as "yyyy-MM-dd", or empty when unknown.</summary>
    public string ReleaseDate { get; set; } = "";
    /// <summary>Small cover picture on the web (about 250 px), or empty.</summary>
    public string CoverUrl { get; set; } = "";
    public DateTime AddedAtUtc { get; set; }
    /// <summary>A song's album (Kind "song"); empty for a release.</summary>
    public string Album { get; set; } = "";

    /// <summary>One song rather than a release.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsSong => string.Equals(Kind, "song", StringComparison.OrdinalIgnoreCase);

    /// <summary>The text the copy button puts on the clipboard: "Artist - Title".</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string CopyText => string.IsNullOrWhiteSpace(Artist) ? Title.Trim() : $"{Artist.Trim()} - {Title.Trim()}";
}
