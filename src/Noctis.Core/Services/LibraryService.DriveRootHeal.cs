using System.Text.Json;
using Noctis.Helpers;
using Noctis.Models;

namespace Noctis.Services;

/// <summary>
/// A library scanned from a whole drive before 12-16 ("W:\" as the music folder, an SD card or USB
/// drive added as a whole): the scan was given "W:" (<see cref="RootPaths"/>) and stored every song
/// as "W:Artist\Album\song.mp3", with that path's id. Healed once as the library loads, from the
/// stored strings alone (the drive need not be there):
/// <list type="bullet">
/// <item>Each such song gets its full path and the id a scan, a drop or the folder watcher computes
/// for it now, keeping everything stored on it (plays, favorite, rating, lyrics) and its journaled
/// state (laid over first, under the old id). The next scan finds every song as it is: nothing
/// removed and added again, nothing taken for a copy ("Skip songs you already have").</item>
/// <item>What holds a song's id elsewhere follows: playlists, the queue, song links, a song's own
/// animated cover, play count import marks. The paths of removed songs (ExcludedFilePaths) and
/// hidden folders are healed too. The play log is the app's (<see cref="HealedTrackIds"/>).</item>
/// <item>The old → new ids are written to <see cref="HealedTrackIdsFileName"/> before anything
/// changes and applied again at every start until the app has moved the play log
/// (<see cref="ForgetHealedTrackIdsAsync"/>): a crash half way loses nothing.</item>
/// </list>
/// </summary>
public partial class LibraryService
{
    internal const string HealedTrackIdsFileName = "healed-track-ids.json";

    /// <inheritdoc />
    public IReadOnlyDictionary<Guid, Guid> HealedTrackIds { get; private set; } = new Dictionary<Guid, Guid>();

    /// <summary>Every store this service reaches took the healed ids this start.</summary>
    private bool _healApplied;

    private string HealedTrackIdsFile => Path.Combine(_persistence.DataDirectory, HealedTrackIdsFileName);

    /// <inheritdoc />
    public Task ForgetHealedTrackIdsAsync()
    {
        if (HealedTrackIds.Count == 0 || !_healApplied) return Task.CompletedTask;
        try { File.Delete(HealedTrackIdsFile); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DebugLog.Write("Library", $"drive root heal: note not deleted: {ex.Message}");
            return Task.CompletedTask;
        }
        HealedTrackIds = new Dictionary<Guid, Guid>();
        return Task.CompletedTask;
    }

    /// <summary>LoadAsync, after the journal overlay and before any index is built.</summary>
    private async Task HealDriveRelativePathsAsync()
    {
        var remap = ReadHealedTrackIds();
        var healed = new List<Track>();
        var merged = new List<Track>();
        HashSet<Guid>? ids = null;
        foreach (var t in _tracks)
        {
            if (!RootPaths.IsDriveRelative(t.FilePath)) continue;
            ids ??= new HashSet<Guid>(_tracks.Select(x => x.Id));
            var path = RootPaths.HealDriveRelative(t.FilePath);
            var id = ComputeFileId(path);
            if (id != t.Id && ids.Contains(id))
            {
                // The library holds the file at its full path already (added again since): one song.
                remap[t.Id] = id;
                merged.Add(t);
                var kept = _tracks.First(x => x.Id == id);
                KeepUserState(kept, t);
                if (!healed.Contains(kept)) healed.Add(kept); // its state goes to the journal below
                continue;
            }
            if (id != t.Id)
            {
                // Store-backed lyrics are keyed by id: re-filed under the new one by the save below.
                t.PrepareLyricsForIdChange();
                remap[t.Id] = id;
            }
            t.FilePath = path;
            t.Id = id;
            ids.Add(id);
            healed.Add(t);
        }

        var hiddenToHeal = _hiddenFolders.Any(RootPaths.IsDriveRelative);
        if (remap.Count == 0 && healed.Count == 0 && !hiddenToHeal) return;
        if (healed.Count + merged.Count > 0)
        {
            DebugLog.Write("Library", $"drive root heal: {healed.Count + merged.Count} song(s) stored without the drive's root " +
                                      $"(\"{merged.Concat(healed).First().FilePath[..2]}…\"), {remap.Count} id(s) moved");
            WriteHealedTrackIds(remap);
        }

        var ok = true;
        if (merged.Count > 0)
        {
            var gone = new HashSet<Track>(merged, ReferenceEqualityComparer.Instance);
            _tracks = _tracks.Where(t => !gone.Contains(t)).ToList();
        }
        if (remap.Count > 0)
        {
            ok &= await TryHealAsync("playlists", HealPlaylistsAsync(remap));
            ok &= await TryHealAsync("queue", HealQueueAsync(remap));
            ok &= await TryHealAsync("animated covers", Task.Run(() => HealAnimatedCovers(remap)));
            ok &= await TryHealAsync("play count import", Task.Run(() => PlayCountImportMarks.For(_persistence.DataDirectory).RemapTrackIds(remap)));
        }
        ok &= await TryHealAsync("settings", HealSettingsAsync(remap));
        if (healed.Count + merged.Count > 0)
        {
            await SaveAsync();
            ok &= await TryHealAsync("index", _sqliteIndex.ReplaceAllAsync(_tracks));
            ok &= await TryHealAsync("journal", _sqliteIndex.UpsertUserStateAsync(healed));
        }
        HealedTrackIds = remap;
        _healApplied = ok;
    }

    /// <summary>What the user put on <paramref name="gone"/>, one file's second row, joins the row that
    /// stays. Plays add up: each row counted its own, as the play log does once both ids are one.</summary>
    internal static void KeepUserState(Track kept, Track gone)
    {
        kept.PlayCount += gone.PlayCount;
        if (gone.LastPlayed is { } played && (kept.LastPlayed is not { } last || played > last)) kept.LastPlayed = played;
        if (gone.DateAdded < kept.DateAdded) kept.DateAdded = gone.DateAdded;
        if (kept.Rating == 0) kept.Rating = gone.Rating;
        if (gone.IsFavorite && !kept.IsFavorite)
        {
            kept.IsFavorite = true;
            kept.FavoritedAt = gone.FavoritedAt;
        }
        kept.IsDisliked |= gone.IsDisliked && !kept.IsFavorite;
        kept.SnoozedUntil ??= gone.SnoozedUntil;
        if (kept.SavedPositionMs == 0) kept.SavedPositionMs = gone.SavedPositionMs;
        if (string.IsNullOrWhiteSpace(kept.Lyrics) && !string.IsNullOrWhiteSpace(gone.Lyrics)) kept.Lyrics = gone.Lyrics;
        if (string.IsNullOrWhiteSpace(kept.SyncedLyrics) && !string.IsNullOrWhiteSpace(gone.SyncedLyrics)) kept.SyncedLyrics = gone.SyncedLyrics;
    }

    private static async Task<bool> TryHealAsync(string what, Task step)
    {
        try
        {
            await step.ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            DebugLog.Write("Library", $"drive root heal: {what} failed: {ex.Message}");
            return false;
        }
    }

    private Dictionary<Guid, Guid> ReadHealedTrackIds()
    {
        try
        {
            if (File.Exists(HealedTrackIdsFile))
                return JsonSerializer.Deserialize<Dictionary<Guid, Guid>>(File.ReadAllText(HealedTrackIdsFile)) ?? new();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            DebugLog.Write("Library", $"drive root heal: note unreadable: {ex.Message}");
        }
        return new Dictionary<Guid, Guid>();
    }

    private void WriteHealedTrackIds(Dictionary<Guid, Guid> remap)
    {
        try
        {
            Directory.CreateDirectory(_persistence.DataDirectory);
            var tmp = HealedTrackIdsFile + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(remap));
            File.Move(tmp, HealedTrackIdsFile, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Healed in memory and in every store below all the same; only a crash before the app
            // moved the play log would leave that log on the old ids.
            DebugLog.Write("Library", $"drive root heal: note not written: {ex.Message}");
        }
    }

    /// <summary>Playlist entries on the new ids, in place; an old id whose new one the playlist
    /// lists already is dropped (the song merged with a copy at its full path).</summary>
    internal static bool RemapPlaylistIds(Playlist playlist, IReadOnlyDictionary<Guid, Guid> remap)
    {
        if (!playlist.TrackIds.Any(remap.ContainsKey) && !playlist.TrackAddedAt.Keys.Any(remap.ContainsKey)) return false;
        var held = new HashSet<Guid>(playlist.TrackIds.Where(id => !remap.ContainsKey(id)));
        var next = new List<Guid>(playlist.TrackIds.Count);
        foreach (var id in playlist.TrackIds)
        {
            if (!remap.TryGetValue(id, out var to)) next.Add(id);
            else if (!held.Contains(to)) next.Add(to);
        }
        playlist.TrackIds.Clear();
        playlist.TrackIds.AddRange(next);
        foreach (var old in playlist.TrackAddedAt.Keys.Where(remap.ContainsKey).ToList())
        {
            var at = playlist.TrackAddedAt[old];
            playlist.TrackAddedAt.Remove(old);
            playlist.TrackAddedAt.TryAdd(remap[old], at);
        }
        return true;
    }

    private async Task HealPlaylistsAsync(IReadOnlyDictionary<Guid, Guid> remap)
    {
        var playlists = await _persistence.LoadPlaylistsAsync().ConfigureAwait(false);
        var changed = false;
        foreach (var playlist in playlists)
            changed |= RemapPlaylistIds(playlist, remap);
        if (changed) await _persistence.SavePlaylistsAsync(playlists).ConfigureAwait(false);
    }

    private async Task HealQueueAsync(IReadOnlyDictionary<Guid, Guid> remap)
    {
        var state = await _persistence.LoadQueueStateAsync().ConfigureAwait(false);
        if (state == null) return;
        var changed = false;
        if (state.CurrentTrackId is { } current && remap.TryGetValue(current, out var now))
        {
            state.CurrentTrackId = now;
            changed = true;
        }
        foreach (var list in new[] { state.UpNextIds, state.HistoryIds, state.RepeatCycleIds, state.OriginalOrderIds })
        {
            if (list == null) continue;
            for (var i = 0; i < list.Count; i++)
            {
                if (!remap.TryGetValue(list[i], out var to)) continue;
                list[i] = to;
                changed = true;
            }
        }
        if (state.ExternalTrackPaths != null)
        {
            foreach (var (id, path) in state.ExternalTrackPaths.ToList())
            {
                if (!RootPaths.IsDriveRelative(path)) continue;
                state.ExternalTrackPaths[id] = RootPaths.HealDriveRelative(path);
                changed = true;
            }
        }
        if (changed) await _persistence.SaveQueueStateAsync(state).ConfigureAwait(false);
    }

    /// <summary>A song's own animated cover is filed by album and song id.</summary>
    private void HealAnimatedCovers(IReadOnlyDictionary<Guid, Guid> remap)
    {
        var byId = new Dictionary<Guid, Track>();
        foreach (var t in _tracks) byId.TryAdd(t.Id, t);
        foreach (var (old, now) in remap)
        {
            if (!byId.TryGetValue(now, out var track)) continue;
            foreach (var ext in AnimatedCoverExtensions)
            {
                var from = _persistence.GetAnimatedCoverPath(track.AlbumId, old, ext);
                var to = _persistence.GetAnimatedCoverPath(track.AlbumId, now, ext);
                if (File.Exists(from) && !File.Exists(to)) File.Move(from, to);
            }
        }
    }

    /// <summary>Song links on the new ids; removed songs' paths and hidden folders from the root.</summary>
    private async Task HealSettingsAsync(IReadOnlyDictionary<Guid, Guid> remap)
    {
        List<AlbumSongLink>? links = null;
        string[]? hidden = null;
        await _persistence.UpdateSettingsAsync(s =>
        {
            if (s.AlbumSongLinks.Any(l => remap.ContainsKey(l.TrackId)))
            {
                foreach (var link in s.AlbumSongLinks)
                    if (remap.TryGetValue(link.TrackId, out var to)) link.TrackId = to;
                links = s.AlbumSongLinks.ToList();
            }
            if (s.ExcludedFilePaths.Any(RootPaths.IsDriveRelative))
                s.ExcludedFilePaths = s.ExcludedFilePaths.Select(RootPaths.HealDriveRelative).Distinct(PathComparison.Comparer).ToList();
            if (s.HiddenLibraryFolders.Any(RootPaths.IsDriveRelative))
            {
                s.HiddenLibraryFolders = s.HiddenLibraryFolders.Select(RootPaths.HealDriveRelative).Distinct(PathComparison.Comparer).ToList();
                hidden = s.HiddenLibraryFolders.Where(f => !string.IsNullOrWhiteSpace(f)).ToArray();
            }
        }).ConfigureAwait(false);
        if (links != null) _albumSongLinks = links;
        if (hidden != null) _hiddenFolders = hidden;
    }
}
