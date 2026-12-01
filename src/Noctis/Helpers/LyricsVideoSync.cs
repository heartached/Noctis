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

    // Clip lengths by path and write time: the clips live under the data folder and are replaced
    // under the same name when the user picks another, so the write time tells the copies apart.
    private static readonly ConcurrentDictionary<(string Path, DateTime Written), TimeSpan> Lengths = new();

    /// <summary>The clip's length if it was read before (no disk access).</summary>
    public static bool TryGetKnownLength(string path, out TimeSpan length)
    {
        length = TimeSpan.Zero;
        try
        {
            return Lengths.TryGetValue((path, File.GetLastWriteTimeUtc(path)), out length);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>The clip's length from its container header (MP4/MOV/M4V, MKV/WebM); zero when
    /// it has none or cannot be read. Reads the disk once per copy; call off the UI thread.</summary>
    public static TimeSpan ReadLength(string path)
    {
        DateTime written;
        try { written = File.GetLastWriteTimeUtc(path); }
        catch { return TimeSpan.Zero; }
        if (Lengths.TryGetValue((path, written), out var known)) return known;
        var length = TimeSpan.Zero;
        try
        {
            // TagLib# knows no .mov by name; a QuickTime file is the same ISO container as MP4.
            using var file = Path.GetExtension(path).Equals(".mov", StringComparison.OrdinalIgnoreCase)
                ? TagLib.File.Create(new TagLib.File.LocalFileAbstraction(path), "taglib/mp4", TagLib.ReadStyle.Average)
                : TagLib.File.Create(path);
            length = file.Properties?.Duration ?? TimeSpan.Zero;
        }
        catch
        {
            // Not a container TagLib knows (GIF) or a damaged file: no length, it loops.
        }
        Lengths[(path, written)] = length;
        return length;
    }

    /// <summary>Tests: a clip of this length without a real container.</summary>
    internal static void RememberLengthForTests(string path, TimeSpan length) =>
        Lengths[(path, File.GetLastWriteTimeUtc(path))] = length;
}
