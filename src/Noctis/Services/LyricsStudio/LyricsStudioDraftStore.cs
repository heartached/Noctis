using System.Text.Json;
using System.Text.Json.Serialization;
using Noctis.Models;

namespace Noctis.Services.LyricsStudio;

/// <summary>
/// A finished-but-unsaved Lyrics Studio result for one track: everything needed to put the
/// review back on screen after the app was closed, without running the speech model again.
/// </summary>
public sealed record LyricsStudioDraft(
    string? FilePath,
    DateTime SavedUtc,
    LyricsStudioSource Source,
    double Confidence,
    string Language,
    int HeardWords,
    IReadOnlyList<AlignedLine> Lines,
    bool Checked = false)
{
    /// <param name="isChecked">"Looks right" was pressed: the song waits for step 3's Save (owner 12-17, design A).</param>
    public static LyricsStudioDraft From(LyricsStudioResult result, IReadOnlyList<AlignedLine>? lines = null, bool isChecked = false) =>
        new(result.Track.FilePath, DateTime.UtcNow, result.Source, result.Confidence, result.Language, result.HeardWords, lines ?? result.Lines, isChecked);

    public LyricsStudioResult ToResult(Track track) =>
        new(track, Lines, Source, Confidence, Language, HeardWords);
}

/// <summary>
/// Keeps Lyrics Studio reviews across restarts: one JSON file per track id under the app's
/// data directory, written the moment a song finishes (and again with the user's edits when
/// they move on or close), deleted when the song is saved or skipped. A missing or unreadable
/// file simply means "nothing to restore" — the model can always run again. A song marked
/// "Looks right" keeps its draft, flagged <see cref="LyricsStudioDraft.Checked"/>, until step 3
/// writes it: checked songs come back after a restart even when not in the page's new list.
/// </summary>
public sealed class LyricsStudioDraftStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _dir;

    public LyricsStudioDraftStore(string directory) => _dir = directory;

    private string PathFor(Guid trackId) => Path.Combine(_dir, trackId.ToString("N") + ".json");

    /// <summary>
    /// Ids of the tracks that have a draft file: one directory listing, so a big selection
    /// only probes (<see cref="TryLoad"/>) the few tracks that can have something to restore.
    /// </summary>
    public HashSet<Guid> ListTrackIds()
    {
        var ids = new HashSet<Guid>();
        try
        {
            if (!Directory.Exists(_dir)) return ids;
            foreach (var path in Directory.EnumerateFiles(_dir, "*.json"))
                if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out var id))
                    ids.Add(id);
        }
        catch (Exception ex)
        {
            DebugLogger.Warn(DebugLogger.Category.Lyrics, "LyricsStudio.DraftListFailed", ex.Message);
        }
        return ids;
    }

    /// <summary>
    /// Ids of the tracks whose draft is checked ("Looks right", not saved yet). Reads every draft
    /// file: call it off the UI thread (the page does, before it opens a Studio).
    /// </summary>
    public HashSet<Guid> ListCheckedTrackIds()
    {
        var ids = new HashSet<Guid>();
        foreach (var id in ListTrackIds())
            if (TryLoad(id, out var draft) && draft.Checked) ids.Add(id);
        return ids;
    }

    public bool TryLoad(Guid trackId, out LyricsStudioDraft draft)
    {
        draft = null!;
        try
        {
            var path = PathFor(trackId);
            if (!File.Exists(path)) return false;
            var loaded = JsonSerializer.Deserialize<LyricsStudioDraft>(File.ReadAllText(path), JsonOptions);
            if (loaded is null || loaded.Lines is null || loaded.Lines.Count == 0) return false;
            draft = loaded;
            return true;
        }
        catch (Exception ex)
        {
            DebugLogger.Warn(DebugLogger.Category.Lyrics, "LyricsStudio.DraftLoadFailed", ex.Message);
            return false;
        }
    }

    public void Save(Guid trackId, LyricsStudioDraft draft)
    {
        try
        {
            Directory.CreateDirectory(_dir);
            var path = PathFor(trackId);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(draft, JsonOptions));
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex)
        {
            DebugLogger.Warn(DebugLogger.Category.Lyrics, "LyricsStudio.DraftSaveFailed", ex.Message);
        }
    }

    public void Delete(Guid trackId)
    {
        try
        {
            var path = PathFor(trackId);
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex)
        {
            DebugLogger.Warn(DebugLogger.Category.Lyrics, "LyricsStudio.DraftDeleteFailed", ex.Message);
        }
    }
}
