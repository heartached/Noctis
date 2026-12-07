using System.Text.Json;

namespace Noctis.Services;

/// <summary>
/// The Wishlist (GitHub #279): releases the user does not own yet and wants to remember,
/// added from an artist page's "not in your library" releases (GitHub #277). Stored as a
/// small list in wishlist.json under the data root; nothing is downloaded, nothing is played.
/// One entry per artist + title (case-insensitive), newest first.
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

    private static List<WishlistItem> Load(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var items = JsonSerializer.Deserialize<List<WishlistItem>>(File.ReadAllText(path));
                if (items != null)
                    return items.Where(i => i != null && !string.IsNullOrWhiteSpace(i.Title)).ToList();
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Wishlist] Load failed: {ex.Message}");
        }
        return new List<WishlistItem>();
    }

    /// <summary>A copy of the list, newest first.</summary>
    public IReadOnlyList<WishlistItem> Items
    {
        get { lock (_gate) return _items.ToList(); }
    }

    public int Count
    {
        get { lock (_gate) return _items.Count; }
    }

    public bool Contains(string? artist, string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return false;
        lock (_gate) return IndexOf(artist, title) >= 0;
    }

    /// <summary>Adds the release at the top; false when it is already there or has no title.</summary>
    public bool Add(WishlistItem item)
    {
        if (item == null || string.IsNullOrWhiteSpace(item.Title)) return false;
        lock (_gate)
        {
            if (IndexOf(item.Artist, item.Title) >= 0) return false;
            if (item.AddedAtUtc == default) item.AddedAtUtc = DateTime.UtcNow;
            _items.Insert(0, item);
            Save();
        }
        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public bool Remove(string? artist, string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return false;
        lock (_gate)
        {
            var index = IndexOf(artist, title);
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

    /// <summary>Called under <see cref="_gate"/>.</summary>
    private int IndexOf(string? artist, string? title)
    {
        var a = (artist ?? string.Empty).Trim();
        var t = (title ?? string.Empty).Trim();
        return _items.FindIndex(i =>
            string.Equals(i.Title.Trim(), t, StringComparison.OrdinalIgnoreCase)
            && string.Equals(i.Artist.Trim(), a, StringComparison.OrdinalIgnoreCase));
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
    /// <summary>"album", "single" or "ep" (Deezer's record_type); anything else reads as album.</summary>
    public string Kind { get; set; } = "album";
    public string Artist { get; set; } = "";
    public string Title { get; set; } = "";
    /// <summary>Release date as "yyyy-MM-dd", or empty when unknown.</summary>
    public string ReleaseDate { get; set; } = "";
    /// <summary>Small cover picture on the web (about 250 px), or empty.</summary>
    public string CoverUrl { get; set; } = "";
    public DateTime AddedAtUtc { get; set; }

    /// <summary>The text the copy button puts on the clipboard: "Artist - Title".</summary>
    public string CopyText => string.IsNullOrWhiteSpace(Artist) ? Title.Trim() : $"{Artist.Trim()} - {Title.Trim()}";
}
