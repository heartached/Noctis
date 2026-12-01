using System.Collections.Concurrent;

namespace Noctis.Helpers;

/// <summary>
/// Whether a song's own lyrics background video plays in step with the song (Discord 11-29,
/// Halil: "local videos are not synced with the music ... they just play on an endless loop").
/// A video chosen for one song (a file, or a music video downloaded from YouTube) that is about
/// as long as the song is that song's music video: it follows the song like a music video does
/// (position, pause, seek, speed, track change) and gets the page's Audio / Video switch. A clip
/// clearly shorter (or far longer) is a loop and keeps looping, as before. The user can switch
/// it per song; album and default videos always loop.
/// </summary>
public static class LyricsVideoSync
{
    /// <summary>Stored per-song choices (AppSettings.LyricsBackgroundSyncModes values).</summary>
    public const string InStepValue = "sync";
    public const string LoopValue = "loop";

    /// <summary>Within this much of the song's length a clip counts as the song's video...</summary>
    public static readonly TimeSpan LengthTolerance = TimeSpan.FromSeconds(20);

    /// <summary>...or within this share of the song's length, whichever is larger (a long song's
    /// video often carries a longer intro or outro).</summary>
    public const double LengthToleranceShare = 0.15;

    /// <summary>
    /// The automatic choice: in step when the clip's length is about the song's, a loop
    /// otherwise, and a loop when either length is unknown (GIFs, unreadable files), which is
    /// what every song video did before.
    /// </summary>
    public static bool PlaysInStepByLength(TimeSpan clip, TimeSpan song)
    {
        if (clip <= TimeSpan.Zero || song <= TimeSpan.Zero) return false;
        var tolerance = Math.Max(LengthTolerance.TotalSeconds, song.TotalSeconds * LengthToleranceShare);
        return Math.Abs((clip - song).TotalSeconds) <= tolerance;
    }

    /// <summary>The stored choice: true = in step, false = loop, null = decided by length.</summary>
    public static bool? ParseMode(string? value) => value switch
    {
        InStepValue => true,
        LoopValue => false,
        _ => null,
    };

    public static string ModeValue(bool inStep) => inStep ? InStepValue : LoopValue;

    // Clip lengths by path, with the write time they were read at. Looked up by path alone, so a
    // menu or a track change can use them without touching the disk (12-01: a clip on a slow or
    // sleeping disk froze the menu while its length was read). A copy replaced under the same name
    // is read again off the UI thread (ReadLength compares the write time there), and a new pick
    // is read when it is chosen (SettingsViewModel.SetLyricsBackgroundOverrideAsync).
    private static readonly ConcurrentDictionary<string, (DateTime Written, TimeSpan Length)> Lengths =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The clip's length if it was read before. No disk access at all (not even a stat).</summary>
    public static bool TryGetKnownLength(string path, out TimeSpan length)
    {
        length = TimeSpan.Zero;
        if (!Lengths.TryGetValue(path, out var known)) return false;
        length = known.Length;
        return true;
    }

    /// <summary>Reads a container's length (tests replace it to count reads or hold them).</summary>
    internal static Func<string, TimeSpan> ContainerReader { get; set; } = ReadContainer;

    /// <summary>The clip's length from its container header (MP4/MOV/M4V, MKV/WebM); zero when
    /// it has none or cannot be read. Reads the disk once per copy; call off the UI thread.</summary>
    public static TimeSpan ReadLength(string path)
    {
        DateTime written;
        try { written = File.GetLastWriteTimeUtc(path); }
        catch { return TimeSpan.Zero; }
        if (Lengths.TryGetValue(path, out var known) && known.Written == written) return known.Length;
        var length = ContainerReader(path);
        Lengths[path] = (written, length);
        return length;
    }

    internal static TimeSpan ReadContainer(string path)
    {
        try
        {
            // TagLib# knows no .mov by name; a QuickTime file is the same ISO container as MP4.
            using var file = Path.GetExtension(path).Equals(".mov", StringComparison.OrdinalIgnoreCase)
                ? TagLib.File.Create(new TagLib.File.LocalFileAbstraction(path), "taglib/mp4", TagLib.ReadStyle.Average)
                : TagLib.File.Create(path);
            return file.Properties?.Duration ?? TimeSpan.Zero;
        }
        catch
        {
            // Not a container TagLib knows (GIF) or a damaged file: no length, it loops.
            return TimeSpan.Zero;
        }
    }

    /// <summary>Tests: a clip of this length without a real container.</summary>
    internal static void RememberLengthForTests(string path, TimeSpan length) =>
        Lengths[path] = (File.GetLastWriteTimeUtc(path), length);

    /// <summary>Tests: forget a clip's length.</summary>
    internal static void ForgetForTests(string path) => Lengths.TryRemove(path, out _);
}
