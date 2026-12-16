using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Noctis.Services.YouTube;

/// <summary>
/// Lines a YouTube music video up with the song by their sound (12-16, see
/// <see cref="MusicVideoAlignment"/>): the video's audio-only stream (its smallest one: ~1-2 MB
/// for a song-length video) and the song's file are decoded by ffmpeg to mono 8 kHz, each into an
/// onset envelope, and the envelopes are compared. Runs once per song and video (the player keeps
/// the result on the song's choice), in the background, never while YouTube asks for a bot check.
/// </summary>
public sealed class MusicVideoAligner
{
    /// <summary>The most of either recording read (a long video is mostly past the song by then).</summary>
    public const int MaxSeconds = 900;
    /// <summary>One decode's limit (a stalled download or file read gives up).</summary>
    public static readonly TimeSpan DecodeTimeout = TimeSpan.FromSeconds(120);

    private readonly IYouTubeVideoSource _source;
    private readonly Func<string?> _ffmpeg;

    public MusicVideoAligner(IYouTubeVideoSource source, Func<string?> ffmpegPath)
    {
        _source = source;
        _ffmpeg = ffmpegPath;
        Decode = DecodeWithFfmpegAsync;
    }

    /// <summary>ffmpeg is there: the line-up can run.</summary>
    public bool IsAvailable => _ffmpeg() is { Length: > 0 } && _source.IsAvailable;

    /// <summary>Decodes a file or an address to an onset envelope (tests replace it).</summary>
    internal Func<string, CancellationToken, Task<float[]?>> Decode { get; set; }

    /// <summary>
    /// The offset of <paramref name="videoId"/> against the song file <paramref name="songPath"/>,
    /// searched within ±<paramref name="maxOffsetMs"/>; null when it could not be measured (no
    /// ffmpeg, no audio address, a decode failed). A result with <see cref="MusicVideoAlignResult.IsConfident"/>
    /// false was measured and is not to be used. Throws only for cancellation.
    /// </summary>
    public async Task<MusicVideoAlignResult?> AlignAsync(string songPath, string videoId, int maxOffsetMs, CancellationToken ct)
    {
        var started = Stopwatch.StartNew();
        string? audioUrl;
        try
        {
            audioUrl = await _source.ResolveAudioUrlAsync(videoId, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            DebugLogger.Warn(DebugLogger.Category.Playback, "MusicVideo.AlignFailed", $"{videoId} audio address: {ex.Message}");
            return null;
        }
        if (string.IsNullOrEmpty(audioUrl)) return null;

        var songTask = Decode(songPath, ct);
        var videoTask = Decode(audioUrl, ct);
        float[]? song, video;
        try
        {
            song = await songTask.ConfigureAwait(false);
            video = await videoTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            DebugLogger.Warn(DebugLogger.Category.Playback, "MusicVideo.AlignFailed", $"{videoId} decode: {ex.Message}");
            return null;
        }
        if (song is null || video is null)
        {
            DebugLogger.Warn(DebugLogger.Category.Playback, "MusicVideo.AlignFailed",
                $"{videoId} decode: {(song is null ? "song" : "video")} gave no sound");
            return null;
        }
        ct.ThrowIfCancellationRequested();
        var result = await Task.Run(() => MusicVideoAlignment.Align(song, video, maxOffsetMs), ct).ConfigureAwait(false);
        DebugLogger.Info(DebugLogger.Category.Playback, "MusicVideo.Align",
            $"{videoId} {result} song={song.Length / (double)MusicVideoAlignment.FramesPerSecond:0} s video={video.Length / (double)MusicVideoAlignment.FramesPerSecond:0} s in {started.ElapsedMilliseconds} ms");
        return result;
    }

    /// <summary>ffmpeg to mono f32 at <see cref="MusicVideoAlignment.SampleRate"/>, read as it comes
    /// into the envelope (nothing but the envelope is kept). Null when ffmpeg is missing or fails.</summary>
    private async Task<float[]?> DecodeWithFfmpegAsync(string source, CancellationToken ct)
    {
        var ffmpeg = _ffmpeg();
        if (string.IsNullOrEmpty(ffmpeg)) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(DecodeTimeout);
        var psi = new ProcessStartInfo
        {
            FileName = ffmpeg,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in new[]
        {
            "-nostats", "-hide_banner", "-loglevel", "error", "-t", MaxSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "-i", source, "-vn", "-map", "0:a:0", "-ac", "1", "-ar", MusicVideoAlignment.SampleRate.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "-f", "f32le", "-",
        }) psi.ArgumentList.Add(a);

        using var p = Process.Start(psi) ?? throw new InvalidOperationException("ffmpeg could not be started");
        using var reg = timeout.Token.Register(() => { try { if (!p.HasExited) p.Kill(true); } catch { } });
        var stderrTask = p.StandardError.ReadToEndAsync(timeout.Token);
        var builder = new MusicVideoAlignment.EnvelopeBuilder();
        var bytes = new byte[64 * 1024];
        var carry = 0;
        var stdout = p.StandardOutput.BaseStream;
        while (true)
        {
            var n = await stdout.ReadAsync(bytes.AsMemory(carry, bytes.Length - carry), timeout.Token).ConfigureAwait(false);
            if (n == 0) break;
            var total = carry + n;
            var whole = total / 4 * 4;
            builder.Add(MemoryMarshal.Cast<byte, float>(bytes.AsSpan(0, whole)));
            carry = total - whole;
            if (carry > 0) Buffer.BlockCopy(bytes, whole, bytes, 0, carry);
        }
        var stderr = await stderrTask.ConfigureAwait(false);
        await p.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (p.ExitCode != 0 || builder.Frames == 0)
        {
            DebugLogger.Warn(DebugLogger.Category.Playback, "MusicVideo.AlignDecodeFailed",
                $"exit={p.ExitCode} frames={builder.Frames} {MusicVideoTraceScrub(stderr)}");
            return null;
        }
        return builder.ToArray();
    }

    /// <summary>ffmpeg's error without the stream address (it carries the user's IP).</summary>
    private static string MusicVideoTraceScrub(string? stderr)
    {
        if (string.IsNullOrWhiteSpace(stderr)) return string.Empty;
        var line = stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? string.Empty;
        line = YtDlpParsing.StderrTail(line, 1);
        return line.Length > 200 ? line[..200] : line;
    }
}
