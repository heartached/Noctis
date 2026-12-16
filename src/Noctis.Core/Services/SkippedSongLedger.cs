using System.Text.Json;
using Noctis.Helpers;
using Noctis.Models;

namespace Noctis.Services;

/// <summary>
/// The files "Skip songs you already have" (AppSettings.SkipKnownSongs) left out of the library,
/// in skipped_songs.json in the data folder: each by path, size and write time, with the copy
/// kept in its stead and the few tags the decision needed. A scan matches an unchanged skipped
/// file by those tags instead of opening it again, and the file is the full list of what was
/// skipped. Losing it costs nothing but a tag read: every entry is checked again on the next scan.
/// </summary>
internal sealed class SkippedSongLedger
{
    internal const string FileName = "skipped_songs.json";

    /// <summary>One skipped file.</summary>
    internal sealed class Entry
    {
        public string Path { get; set; } = string.Empty;
        public long Size { get; set; }
        public long WriteTicksUtc { get; set; }
        public string KeptPath { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string Artist { get; set; } = string.Empty;
        public string Album { get; set; } = string.Empty;
        public int Disc { get; set; }
        /// <summary>Null in a list saved before 12-16's track number rule: that file is read again.</summary>
        public int? TrackNumber { get; set; }
        public long DurationMs { get; set; }
        public bool Explicit { get; set; }
        public ReleaseType ReleaseType { get; set; }
        public bool ReleaseTypeFromTag { get; set; }
        public string Codec { get; set; } = string.Empty;
        public int Bitrate { get; set; }
        public int SampleRate { get; set; }
        public int BitsPerSample { get; set; }
    }

    private sealed class Document
    {
        public List<Entry> Skipped { get; set; } = new();
    }

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private readonly Dictionary<string, Entry> _byPath;

    private SkippedSongLedger(IEnumerable<Entry> entries)
    {
        _byPath = new Dictionary<string, Entry>(PathComparison.Comparer);
        foreach (var e in entries)
        {
            if (string.IsNullOrWhiteSpace(e.Path)) continue;
            // Written by a scan of a whole drive before 12-16: "W:Artist\song.mp3" (RootPaths).
            e.Path = RootPaths.HealDriveRelative(e.Path);
            e.KeptPath = RootPaths.HealDriveRelative(e.KeptPath);
            _byPath[e.Path] = e;
        }
    }

    public IReadOnlyCollection<Entry> Entries => _byPath.Values;

    public static SkippedSongLedger Empty() => new(Array.Empty<Entry>());

    internal static string PathIn(string dataDirectory) => System.IO.Path.Combine(dataDirectory, FileName);

    /// <summary>The ledger in <paramref name="dataDirectory"/>; empty when there is none or it
    /// cannot be read.</summary>
    public static SkippedSongLedger Load(string dataDirectory)
    {
        try
        {
            var path = PathIn(dataDirectory);
            if (!File.Exists(path)) return new SkippedSongLedger(Array.Empty<Entry>());
            using var stream = File.OpenRead(path);
            var doc = JsonSerializer.Deserialize<Document>(stream, Json);
            return new SkippedSongLedger(doc?.Skipped ?? new List<Entry>());
        }
        catch (Exception ex)
        {
            DebugLog.Write("Library", $"Skipped songs list unreadable, starting over: {ex.Message}");
            return new SkippedSongLedger(Array.Empty<Entry>());
        }
    }

    /// <summary>Writes <paramref name="entries"/> as the ledger; no file at all when there are none.</summary>
    public static void Save(string dataDirectory, IEnumerable<Entry> entries)
    {
        try
        {
            var list = entries.OrderBy(e => e.Path, StringComparer.OrdinalIgnoreCase).ToList();
            var path = PathIn(dataDirectory);
            if (list.Count == 0)
            {
                if (File.Exists(path)) File.Delete(path);
                return;
            }
            Directory.CreateDirectory(dataDirectory);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new Document { Skipped = list }, Json);
            AtomicFileWriter.WriteAllBytes(path, bytes);
        }
        catch (Exception ex)
        {
            DebugLog.Write("Library", $"Skipped songs list not saved: {ex.Message}");
        }
    }

    /// <summary>The entry for the file at <paramref name="path"/> when it is still the file that
    /// was skipped (same size and write time).</summary>
    public Entry? Find(string path, long size, DateTime lastWriteUtc)
        => _byPath.TryGetValue(path, out var e) && e.Size == size && e.WriteTicksUtc == lastWriteUtc.Ticks
            ? e : null;

    public static Entry From(Track skipped, Track kept) => new()
    {
        Path = skipped.FilePath,
        Size = skipped.FileSize,
        WriteTicksUtc = skipped.LastModified.Ticks,
        KeptPath = kept.FilePath,
        Title = skipped.Title,
        Artist = skipped.Artist,
        Album = skipped.Album,
        Disc = skipped.DiscNumber,
        TrackNumber = skipped.TrackNumber,
        DurationMs = (long)skipped.Duration.TotalMilliseconds,
        Explicit = skipped.IsExplicit,
        ReleaseType = skipped.ReleaseType,
        ReleaseTypeFromTag = skipped.ReleaseTypeFromTag,
        Codec = skipped.Codec ?? string.Empty,
        Bitrate = skipped.Bitrate,
        SampleRate = skipped.SampleRate,
        BitsPerSample = skipped.BitsPerSample,
    };

    /// <summary>The skipped file as the matcher sees it, from its remembered tags (no file read).</summary>
    public static Track ToTrack(Entry e, Guid id) => new()
    {
        Id = id,
        FilePath = e.Path,
        FileSize = e.Size,
        LastModified = new DateTime(e.WriteTicksUtc, DateTimeKind.Utc),
        Title = e.Title,
        Artist = e.Artist,
        Album = e.Album,
        DiscNumber = e.Disc,
        TrackNumber = e.TrackNumber ?? 0,
        Duration = TimeSpan.FromMilliseconds(e.DurationMs),
        IsExplicit = e.Explicit,
        ReleaseType = e.ReleaseType,
        ReleaseTypeFromTag = e.ReleaseTypeFromTag,
        Codec = e.Codec,
        Bitrate = e.Bitrate,
        SampleRate = e.SampleRate,
        BitsPerSample = e.BitsPerSample,
        SourceType = SourceType.Local,
    };
}
