using System.Text.Json;

namespace Noctis.Services;

/// <summary>
/// GitHub #283: albums whose cover was looked for and not found (no picture in the representative
/// file, no cover image in its folder), with what the file and folder looked like then. The artwork
/// heal (<see cref="LibraryService.BackfillMissingArtworkAsync"/>) runs at every start-up and after
/// every scan, and re-opened the representative file of every such album each time: on a big library
/// with many albums without art that kept the music drive busy after each launch for nothing. While
/// the file (size, write time), its folder (a cover image added or removed changes the folder's write
/// time) and the embedded-artwork setting are as they were, the album is not opened again.
/// Kept in a small JSON file in the data folder; null path = memory only.
/// </summary>
internal sealed class ArtlessAlbumMemo
{
    /// <summary>What the representative file and its folder looked like when the album was found without art.</summary>
    public sealed record Stamp(string Path, long Length, DateTime FileWrittenUtc, DateTime FolderWrittenUtc, bool Embedded);

    private readonly string? _path;
    private readonly object _gate = new();
    private Dictionary<Guid, Stamp>? _albums;
    private bool _dirty;

    public ArtlessAlbumMemo(string? path) => _path = path;

    /// <summary>The file's and folder's state now; null when either cannot be read (the album is then opened).</summary>
    public static Stamp? Probe(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return null;
        try
        {
            var file = new FileInfo(filePath);
            if (!file.Exists || file.Directory is not { Exists: true } folder) return null;
            return new Stamp(file.FullName, file.Length, file.LastWriteTimeUtc, folder.LastWriteTimeUtc, MetadataService.UseEmbeddedArtwork);
        }
        catch { return null; }
    }

    /// <summary>The album was found without art and nothing it was looked for in has changed since.</summary>
    public bool StillArtless(Guid albumId, Stamp now)
    {
        lock (_gate)
            return Albums().TryGetValue(albumId, out var then) && then == now;
    }

    public void MarkArtless(Guid albumId, Stamp stamp)
    {
        lock (_gate)
        {
            var albums = Albums();
            if (albums.TryGetValue(albumId, out var then) && then == stamp) return;
            albums[albumId] = stamp;
            _dirty = true;
        }
    }

    public void Forget(Guid albumId)
    {
        lock (_gate)
            if (Albums().Remove(albumId)) _dirty = true;
    }

    public int Count { get { lock (_gate) return Albums().Count; } }

    /// <summary>Writes the file when something changed (atomically, through a temp file).</summary>
    public void Save()
    {
        if (_path is null) return;
        try
        {
            string json;
            lock (_gate)
            {
                if (!_dirty) return;
                json = JsonSerializer.Serialize(Albums());
                _dirty = false;
            }
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(_path)!);
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, _path, overwrite: true);
        }
        catch (Exception ex)
        {
            lock (_gate) _dirty = true;
            DebugLog.Write("Library", $"artwork: could not save the list of albums without art: {ex.Message}");
        }
    }

    private Dictionary<Guid, Stamp> Albums()
    {
        if (_albums is not null) return _albums;
        try
        {
            if (_path is not null && File.Exists(_path))
            {
                using var stream = File.OpenRead(_path);
                _albums = JsonSerializer.Deserialize<Dictionary<Guid, Stamp>>(stream);
            }
        }
        catch { /* unreadable: every album is looked at once more */ }
        return _albums ??= new Dictionary<Guid, Stamp>();
    }
}
