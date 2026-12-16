using System.Collections.Concurrent;
using System.Text.Json;
using Noctis.Models;

namespace Noctis.Services;

/// <summary>
/// What the last play count import (Last.fm / ListenBrainz, <see cref="PlayCountImportMatcher.Apply"/>)
/// left for plays that reach this computer later from a linked one (PlaySync.Count). An imported
/// total already holds every play the service had: plays of the other computer that had not synced
/// yet were in it, and counting them again when they arrived counted them twice (12-13).
/// <para>The rule: the result is the same as if the import had run after those plays arrived. With
/// "keep the higher" that is max(Noctis's count with them, the imported total), so per song the
/// import remembers its time and its <see cref="Mark.Headroom"/>: how far the imported total was
/// above Noctis's own count. A play from before the import that arrives later uses up one of the
/// headroom (it was one of the plays only the service had counted) and does not count; once none
/// is left, such plays count again (Noctis then has more plays than the service). With "replace"
/// the imported total is the count whatever Noctis had, so every play from before the import is in
/// it. Plays after the import always count. A later import replaces a song's mark.</para>
/// <para>This computer's own (play_count_import.json in the data folder), not synced: the other
/// computer gets the imported total as the song's count (the higher count wins) and counts the
/// arriving plays itself against its own count. No mark (an older file, no import): plays count as
/// before.</para>
/// </summary>
public sealed class PlayCountImportMarks
{
    public const string FileName = "play_count_import.json";

    /// <summary>One song's import: when it was read up to, and how many plays from before then the
    /// imported total still holds beyond what Noctis counted.</summary>
    public sealed class Mark
    {
        [System.Text.Json.Serialization.JsonExtensionData]
        public Dictionary<string, JsonElement>? ExtensionData { get; set; }

        public DateTime AtUtc { get; set; }
        public int Headroom { get; set; }
        /// <summary>"Replace": every play from before <see cref="AtUtc"/> is in the imported total.</summary>
        public bool All { get; set; }
    }

    private sealed class FileShape
    {
        [System.Text.Json.Serialization.JsonExtensionData]
        public Dictionary<string, JsonElement>? ExtensionData { get; set; }
        public int Version { get; set; } = 1;
        public Dictionary<Guid, Mark> Songs { get; set; } = new();
    }

    private static readonly ConcurrentDictionary<string, PlayCountImportMarks> Shared = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The one instance for a data folder: the import and the sync of the same computer
    /// must share the marks they change.</summary>
    public static PlayCountImportMarks For(string dataDirectory) =>
        Shared.GetOrAdd(Path.GetFullPath(dataDirectory), dir => new PlayCountImportMarks(Path.Combine(dir, FileName)));

    private readonly object _lock = new();
    private readonly string _path;
    private FileShape? _file;

    public PlayCountImportMarks(string path) => _path = path;

    /// <summary>Settings › Reset Everything: forgets every mark, in memory and on disk (the play
    /// counts they belong to are gone with the library).</summary>
    public void Clear()
    {
        lock (_lock)
        {
            _file = new FileShape();
            try { File.Delete(_path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>A copy of a song's mark, or null.</summary>
    public Mark? Get(Guid trackId)
    {
        lock (_lock)
        {
            return Load().Songs.TryGetValue(trackId, out var m) ? new Mark { AtUtc = m.AtUtc, Headroom = m.Headroom, All = m.All } : null;
        }
    }

    /// <summary>The marks of songs whose id changed (a library scanned from a whole drive, healed
    /// as it loads: LibraryService.DriveRootHeal) go to their new ids.</summary>
    public void RemapTrackIds(IReadOnlyDictionary<Guid, Guid> remap)
    {
        lock (_lock)
        {
            var file = Load();
            var changed = false;
            foreach (var (old, now) in remap)
            {
                if (!file.Songs.Remove(old, out var mark)) continue;
                file.Songs.TryAdd(now, mark);
                changed = true;
            }
            if (changed) Save();
        }
    }

    /// <summary>
    /// The import wrote <paramref name="imported"/> on songs whose count was <c>before</c>, reading
    /// the service up to <paramref name="importedToUtc"/>. Called by <see cref="PlayCountImportMatcher.Apply"/>.
    /// </summary>
    public void Record(IEnumerable<(Guid TrackId, int Before, int Imported)> songs, PlayCountImportMode mode, DateTime importedToUtc)
    {
        lock (_lock)
        {
            var file = Load();
            var changed = false;
            foreach (var (id, before, imported) in songs)
            {
                if (mode == PlayCountImportMode.Replace)
                {
                    file.Songs[id] = new Mark { AtUtc = importedToUtc, All = true };
                    changed = true;
                }
                else if (imported > before)
                {
                    file.Songs[id] = new Mark { AtUtc = importedToUtc, Headroom = imported - before };
                    changed = true;
                }
                else changed |= file.Songs.Remove(id); // Noctis had them all: nothing to take in
            }
            if (changed) Save();
        }
    }

    /// <summary>
    /// True when <paramref name="play"/>, arriving from a linked computer, is one the song's
    /// imported total already holds (see the class remarks), so it must not count again. Uses up
    /// one of the headroom.
    /// </summary>
    public bool TryAbsorb(Track track, PlayHistoryEvent play)
    {
        lock (_lock)
        {
            if (!Load().Songs.TryGetValue(track.Id, out var mark)) return false;
            if (Utc(play.PlayedAtUtc) >= mark.AtUtc) return false;
            if (mark.All) return true;
            if (mark.Headroom <= 0) return false;
            if (--mark.Headroom == 0) _file!.Songs.Remove(track.Id);
            Save();
            return true;
        }
    }

    private FileShape Load()
    {
        if (_file != null) return _file;
        try
        {
            if (File.Exists(_path))
                _file = JsonSerializer.Deserialize<FileShape>(File.ReadAllText(_path));
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            DebugLogger.Warn(DebugLogger.Category.State, "PlayCountImportMarks", $"unreadable, plays count as before: {ex.Message}");
        }
        _file ??= new FileShape();
        _file.Songs ??= new Dictionary<Guid, Mark>();
        foreach (var m in _file.Songs.Values) if (m != null) m.AtUtc = Utc(m.AtUtc);
        foreach (var gone in _file.Songs.Where(kv => kv.Value == null).Select(kv => kv.Key).ToList()) _file.Songs.Remove(gone);
        return _file;
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_file));
            File.Move(tmp, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DebugLogger.Warn(DebugLogger.Category.State, "PlayCountImportMarks", $"not saved: {ex.Message}");
        }
    }

    private static DateTime Utc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
    };
}
