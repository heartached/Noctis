using System.Text.Json;
using System.Text.Json.Serialization;
using Noctis.Helpers;

namespace Noctis.Services.YouTube;

/// <summary>What a song's music video is: a YouTube video, or deliberately none.</summary>
public enum MusicVideoChoiceKind { Video, NoVideo }

/// <summary>Who decided: the user (wins, never searched over) or the automatic match.</summary>
public enum MusicVideoChoiceSource { User, Auto }

/// <summary>
/// One song's music video choice. Kept in a shape that could be shared later (Discord ask:
/// "users could suggest the right link and upvote it"; Noctis has no server for that, 11-25):
/// besides the local track id it carries the song's artist/title <see cref="MatchKey"/>, its
/// length and the plain YouTube video id, nothing machine-specific.
/// </summary>
public sealed class MusicVideoChoice
{
    /// <summary>"track:{id:N}", this library's song.</summary>
    public string TrackKey { get; set; } = string.Empty;
    /// <summary>Portable song key (<see cref="MusicVideoMatcher.MatchKey"/>).</summary>
    public string MatchKey { get; set; } = string.Empty;
    public string Artist { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public int DurationSeconds { get; set; }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public MusicVideoChoiceKind Kind { get; set; }
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public MusicVideoChoiceSource Source { get; set; }

    /// <summary>The YouTube video id (Kind = Video).</summary>
    public string? VideoId { get; set; }
    /// <summary>The video's title when chosen, for the "Wrong video?" dialog.</summary>
    public string? VideoTitle { get; set; }
    public DateTime UpdatedUtc { get; set; }

    /// <summary>The <see cref="MusicVideoMatcher.Version"/> an automatic match was made with (0:
    /// before 12-01). An older automatic match is searched again once; a user's choice never is.</summary>
    public int MatcherVersion { get; set; }

    /// <summary>"Save this video": the saved copy of <see cref="VideoId"/> (the song's own clip
    /// under the data folder), or null.</summary>
    public string? SavedFile { get; set; }

    /// <summary>The YouTube video <see cref="SavedFile"/> is a copy of (it may differ from
    /// <see cref="VideoId"/> only between a new pick and the copy's removal).</summary>
    public string? SavedVideoId { get; set; }

    /// <summary>The ⋯ menu's Video offset (12-13): how far <see cref="VideoId"/> runs ahead of the
    /// song, in ms (positive skips an intro that long). It belongs to this video: another video
    /// for the song starts at 0. Missing in older files: 0.</summary>
    public int VideoOffsetMs { get; set; }

    /// <summary>The user set <see cref="VideoOffsetMs"/> in the menu (12-16): the line-up by sound
    /// never changes it again. A non-zero offset from before 12-16 (no <see cref="AlignedVideoId"/>)
    /// counts as the user's too.</summary>
    public bool VideoOffsetByUser { get; set; }

    /// <summary>The video the line-up by sound ran for (12-16), whatever it found: it does not run
    /// again for it. Its offset, when it was sure, is <see cref="VideoOffsetMs"/>.</summary>
    public string? AlignedVideoId { get; set; }

    /// <summary>The line-up by sound may still run for <see cref="VideoId"/> and set its offset.</summary>
    [JsonIgnore]
    public bool NeedsAlignment =>
        Kind == MusicVideoChoiceKind.Video && !string.IsNullOrEmpty(VideoId)
        && !string.Equals(AlignedVideoId, VideoId, StringComparison.Ordinal)
        && !VideoOffsetByUser && VideoOffsetMs == 0;
}

/// <summary>
/// The per-song music video choices, in <c>music_video_choices.json</c> under the data folder.
/// Small (one entry per song played with the feature on), read once, written atomically on
/// each change. Thread-safe: the automatic search writes from a worker.
/// </summary>
public sealed class MusicVideoChoiceStore
{
    private const int FileVersion = 1;
    private readonly string _path;
    private readonly object _lock = new();
    private Dictionary<string, MusicVideoChoice>? _choices;

    public MusicVideoChoiceStore(string path) => _path = path;

    public static string KeyFor(Guid trackId) => "track:" + trackId.ToString("N");

    public MusicVideoChoice? Get(Guid trackId)
    {
        lock (_lock)
        {
            return Load().TryGetValue(KeyFor(trackId), out var c) ? Clone(c) : null;
        }
    }

    public void Set(MusicVideoChoice choice)
    {
        lock (_lock)
        {
            Load()[choice.TrackKey] = Clone(choice);
            Save();
        }
    }

    public bool Remove(Guid trackId)
    {
        lock (_lock)
        {
            if (!Load().Remove(KeyFor(trackId))) return false;
            Save();
            return true;
        }
    }

    /// <summary>The offset of the song's video <paramref name="videoId"/>; false (nothing written)
    /// when the song's choice is no longer that video.</summary>
    public bool SetVideoOffset(Guid trackId, string videoId, int offsetMs)
    {
        lock (_lock)
        {
            if (!Load().TryGetValue(KeyFor(trackId), out var c) || c.Kind != MusicVideoChoiceKind.Video
                || !string.Equals(c.VideoId, videoId, StringComparison.Ordinal))
                return false;
            if (c.VideoOffsetMs != offsetMs || !c.VideoOffsetByUser)
            {
                c.VideoOffsetMs = offsetMs;
                c.VideoOffsetByUser = true; // the user's: the line-up by sound leaves it alone
                Save();
            }
            return true;
        }
    }

    /// <summary>
    /// The line-up by sound's outcome for the song's video <paramref name="videoId"/> (12-16):
    /// <paramref name="offsetMs"/> becomes its offset, or with null (not sure) it stays; either
    /// way the video is marked as lined up. Nothing is written, and false returned, when the
    /// song's choice is no longer that video or the user has set its offset meanwhile.
    /// </summary>
    public bool SetAlignedOffset(Guid trackId, string videoId, int? offsetMs)
    {
        lock (_lock)
        {
            if (!Load().TryGetValue(KeyFor(trackId), out var c) || c.Kind != MusicVideoChoiceKind.Video
                || !string.Equals(c.VideoId, videoId, StringComparison.Ordinal) || !c.NeedsAlignment)
                return false;
            c.AlignedVideoId = videoId;
            if (offsetMs is { } ms) c.VideoOffsetMs = ms;
            Save();
            return offsetMs is not null;
        }
    }

    /// <summary>Settings › Reset Everything: forgets every choice, in memory and on disk.</summary>
    public void Clear()
    {
        lock (_lock)
        {
            _choices = new Dictionary<string, MusicVideoChoice>(StringComparer.OrdinalIgnoreCase);
            try { if (File.Exists(_path)) File.Delete(_path); }
            catch (Exception ex) { DebugLogger.Warn(DebugLogger.Category.State, "MusicVideo.ChoicesClearFailed", ex.Message); }
        }
    }

    /// <summary>Every stored choice (tests, a future export).</summary>
    public IReadOnlyList<MusicVideoChoice> All()
    {
        lock (_lock) return Load().Values.Select(Clone).ToList();
    }

    private sealed class FileShape
    {
        public int Version { get; set; } = FileVersion;
        public List<MusicVideoChoice> Choices { get; set; } = new();
    }

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private Dictionary<string, MusicVideoChoice> Load()
    {
        if (_choices != null) return _choices;
        _choices = new Dictionary<string, MusicVideoChoice>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (File.Exists(_path))
            {
                var shape = JsonSerializer.Deserialize<FileShape>(File.ReadAllText(_path), Json);
                foreach (var c in shape?.Choices ?? new List<MusicVideoChoice>())
                    if (!string.IsNullOrEmpty(c.TrackKey)) _choices[c.TrackKey] = c;
            }
        }
        catch (Exception ex)
        {
            DebugLogger.Warn(DebugLogger.Category.State, "MusicVideo.ChoicesReadFailed", ex.Message);
        }
        return _choices;
    }

    private void Save()
    {
        try
        {
            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var shape = new FileShape { Choices = _choices!.Values.OrderBy(c => c.TrackKey, StringComparer.Ordinal).ToList() };
            AtomicFileWriter.WriteAllBytes(_path, JsonSerializer.SerializeToUtf8Bytes(shape, Json));
        }
        catch (Exception ex)
        {
            DebugLogger.Warn(DebugLogger.Category.State, "MusicVideo.ChoicesWriteFailed", ex.Message);
        }
    }

    private static MusicVideoChoice Clone(MusicVideoChoice c) => new()
    {
        TrackKey = c.TrackKey,
        MatchKey = c.MatchKey,
        Artist = c.Artist,
        Title = c.Title,
        DurationSeconds = c.DurationSeconds,
        Kind = c.Kind,
        Source = c.Source,
        VideoId = c.VideoId,
        VideoTitle = c.VideoTitle,
        UpdatedUtc = c.UpdatedUtc,
        MatcherVersion = c.MatcherVersion,
        SavedFile = c.SavedFile,
        SavedVideoId = c.SavedVideoId,
        VideoOffsetMs = c.VideoOffsetMs,
        VideoOffsetByUser = c.VideoOffsetByUser,
        AlignedVideoId = c.AlignedVideoId,
    };
}
