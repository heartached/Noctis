using System;
using System.ComponentModel;
using System.IO;
using System.Text;
using Noctis.Services;

namespace Noctis.Controls;

/// <summary>
/// Diagnostic, off unless NOCTIS_MV_TRACE names a file: one timestamped line per music video
/// event (the player's placement flips, every decoder start / first frame / seek / buffering /
/// failure, every presented frame, the yt-dlp and MusicVideo.* log lines and LibVLC's own
/// warnings for the video decoders). A stream URL carries the user's IP: only its itag and
/// client are written. Costs one environment read when off.
/// </summary>
internal static class MusicVideoTrace
{
    private static readonly string? Path = Environment.GetEnvironmentVariable("NOCTIS_MV_TRACE");
    private static readonly object Gate = new();
    private static StreamWriter? _writer;
    private static bool _hooked;

    public static bool IsOn => !string.IsNullOrWhiteSpace(Path);

    public static void Write(string line)
    {
        if (!IsOn) return;
        lock (Gate)
        {
            try
            {
                _writer ??= new StreamWriter(new FileStream(Path!, FileMode.Append, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false)) { AutoFlush = true };
                _writer.WriteLine($"{DateTime.Now:HH:mm:ss.fff}|{Environment.TickCount64}|{line}");
            }
            catch (IOException) { }
        }
    }

    /// <summary>A log line without stream addresses (they carry the user's IP).</summary>
    public static string Scrub(string message) =>
        System.Text.RegularExpressions.Regex.Replace(message, @"(videoplayback|googlevideo\.com)[^\s""']*", "$1<url>");

    /// <summary>A source as the trace may show it: a file's name, a stream's itag and client.</summary>
    public static string Describe(string? source)
    {
        if (string.IsNullOrEmpty(source)) return "(none)";
        if (!VideoBackdrop.IsRemoteSource(source)) return System.IO.Path.GetFileName(source);
        try
        {
            var q = new Uri(source).Query;
            string? Get(string key)
            {
                foreach (var part in q.TrimStart('?').Split('&'))
                    if (part.StartsWith(key + "=", StringComparison.Ordinal)) return Uri.UnescapeDataString(part[(key.Length + 1)..]);
                return null;
            }
            return $"<stream itag={Get("itag") ?? "?"} c={Get("c") ?? "?"} mime={Get("mime") ?? "?"} clen={Get("clen") ?? "?"} #{source.GetHashCode() & 0xffff:x4}>";
        }
        catch (UriFormatException) { return "<stream>"; }
    }

    /// <summary>Follows <paramref name="model"/>'s music video properties and the app's
    /// MusicVideo / YtDlp / backdrop log lines (once per process).</summary>
    public static void Watch(INotifyPropertyChanged model, Func<string, string?> read)
    {
        if (!IsOn || _hooked) return;
        _hooked = true;
        model.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is "CurrentMusicVideoPath" or "IsStreamingMusicVideo" or "HasMusicVideo"
                or "ShowsMusicVideoInCover" or "ShowsMusicVideoBackdrop" or "ShowsMusicVideoFullSize"
                or "IsWatchingMusicVideo" or "IsPlaying" or "CurrentTrack")
                Write($"VM {e.PropertyName}={read(e.PropertyName!)}");
        };
        DebugLogger.IsEnabled = true;
        DebugLogger.EntryAdded += entry =>
        {
            var a = entry.Action;
            if (a.StartsWith("MusicVideo", StringComparison.Ordinal) || a.StartsWith("YtDlp", StringComparison.Ordinal)
                || a.Contains("Backdrop", StringComparison.Ordinal) || a.EndsWith(".Start", StringComparison.Ordinal)
                || a.EndsWith(".Stop", StringComparison.Ordinal) || a.Contains("Seek", StringComparison.Ordinal))
                Write($"LOG {entry.Level} {a} | {entry.Metadata}");
        };
    }
}
