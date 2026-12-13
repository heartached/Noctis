using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Noctis.Services;

/// <summary>
/// Animated covers for the Discord card (Settings → Integrations → Discord, owner 12-13). Discord
/// shows a moving image only when the link gives it an animated GIF (measured 12-13: its image
/// proxy passes a GIF on with every frame, and flattens an animated WebP to one frame). An
/// album's loop is an .mp4 or .webm of 15 to 120 MB, so ffmpeg makes a small square GIF of it
/// once, kept in <c>&lt;data&gt;/cache/discord_covers</c>; the artwork relay then serves that file.
/// <para>
/// The loop is decoded once into a small raw clip (the slow part: they are 4K), and the GIF is
/// made from that, stepping down in size, frame rate and colours until it fits
/// <see cref="TargetBytes"/>: real loops came out between 45 KB and 5.6 MB at the first step.
/// A loop that cannot be made small enough is remembered and not tried again.
/// </para>
/// </summary>
public sealed class DiscordMotionCovers
{
    /// <summary>What a GIF should stay under: it goes up the user's own line, through the relay
    /// (30 s per request), every time Discord's copy runs out.</summary>
    internal const long TargetBytes = 2_500_000;
    /// <summary>The smallest step is taken up to here; past it the loop gets no GIF.</summary>
    internal const long HardLimitBytes = 4_000_000;
    /// <summary>Loops run 10 to 50 s; anything longer is cut here (also bounds the raw clip).</summary>
    internal const int MaxSeconds = 60;
    /// <summary>GIFs kept; the oldest go when a new one is made.</summary>
    internal const int MaxCached = 60;

    /// <summary>Side in pixels, frames per second, colours: tried in this order.</summary>
    internal static readonly (int Size, int Fps, int Colors)[] Steps = { (160, 15, 128), (128, 12, 64), (96, 10, 48) };

    private readonly string _folder;
    private readonly Func<string?> _ffmpegPath;
    private readonly SemaphoreSlim _oneAtATime = new(1, 1);
    private readonly object _gate = new();
    private readonly Dictionary<string, Task<string?>> _running = new(StringComparer.Ordinal);

    /// <summary>Tests: runs ffmpeg (exe, arguments, time allowed) and returns its exit code.</summary>
    internal Func<string, IReadOnlyList<string>, TimeSpan, CancellationToken, Task<int>> Runner { get; set; } = RunAsync;

    /// <param name="folder">Where the GIFs are kept (made when first needed).</param>
    /// <param name="ffmpegPath">ffmpeg, or null when there is none: then no loop gets a GIF.</param>
    public DiscordMotionCovers(string folder, Func<string?> ffmpegPath)
    {
        _folder = folder;
        _ffmpegPath = ffmpegPath;
    }

    public string Folder => _folder;

    /// <summary>The loop's GIF when it is made already, else null. Cheap: two file checks.</summary>
    public string? TryGet(string loopPath)
    {
        var key = KeyFor(loopPath);
        if (key is null) return null;
        var gif = Path.Combine(_folder, key + ".gif");
        try { return File.Exists(gif) ? gif : null; }
        catch { return null; }
    }

    /// <summary>The loop was tried and gets no GIF (too big at every step, or ffmpeg could not read it).</summary>
    public bool IsKnownUnusable(string loopPath)
    {
        var key = KeyFor(loopPath);
        if (key is null) return true;
        try { return File.Exists(Path.Combine(_folder, key + ".none")); }
        catch { return true; }
    }

    /// <summary>
    /// Makes the loop's GIF (or returns the one already made). Null when it cannot be made. One
    /// conversion runs at a time, and a loop asked for twice is converted once.
    /// </summary>
    public Task<string?> EnsureAsync(string loopPath, CancellationToken ct = default)
    {
        if (TryGet(loopPath) is { } ready) return Task.FromResult<string?>(ready);
        var key = KeyFor(loopPath);
        if (key is null) return Task.FromResult<string?>(null);
        lock (_gate)
        {
            if (_running.TryGetValue(key, out var running)) return running;
            var task = Task.Run(() => ConvertAsync(loopPath, key, ct), CancellationToken.None);
            _running[key] = task;
            _ = task.ContinueWith(_ => { lock (_gate) _running.Remove(key); }, TaskScheduler.Default);
            return task;
        }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long Length, long Ticks, string Key)> KeyMemo = new(StringComparer.OrdinalIgnoreCase);
    private const int KeySampleBytes = 16 * 1024;

    /// <summary>
    /// A name for the loop's bytes as they are now: the path, the size, and the first and last
    /// 16 KB. A replaced loop gets a new GIF (and so a new link, which Discord then fetches).
    /// Not the write time: Noctis sets that itself each time a fetched loop is used (so the
    /// cache drops it last, AnimatedArtworkCache.Touch), and with it in the name every visit to
    /// the album page threw the GIF away and put the still cover back on the card. The write
    /// time only saves reading the file again while it has not changed. Null when the file
    /// cannot be read.
    /// </summary>
    internal static string? KeyFor(string loopPath)
    {
        try
        {
            var file = new FileInfo(loopPath);
            if (!file.Exists) return null;
            var full = file.FullName;
            var length = file.Length;
            var ticks = file.LastWriteTimeUtc.Ticks;
            if (KeyMemo.TryGetValue(full, out var known) && known.Length == length && known.Ticks == ticks) return known.Key;

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            hash.AppendData(Encoding.UTF8.GetBytes($"{full.ToUpperInvariant()}|{length}|v2"));
            using (var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                var buffer = new byte[KeySampleBytes];
                var n = fs.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
                hash.AppendData(buffer, 0, n);
                if (length > KeySampleBytes * 2L)
                {
                    fs.Seek(-KeySampleBytes, SeekOrigin.End);
                    n = fs.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
                    hash.AppendData(buffer, 0, n);
                }
            }
            var key = Convert.ToHexStringLower(hash.GetHashAndReset())[..24];
            KeyMemo[full] = (length, ticks, key);
            return key;
        }
        catch { return null; }
    }

    private async Task<string?> ConvertAsync(string loopPath, string key, CancellationToken ct)
    {
        var ffmpeg = SafeFfmpeg();
        if (ffmpeg is null)
        {
            DebugLog.Write("Discord", "No animated cover for Discord: ffmpeg was not found.");
            return null;
        }

        await _oneAtATime.WaitAsync(ct).ConfigureAwait(false);
        var gif = Path.Combine(_folder, key + ".gif");
        var raw = Path.Combine(_folder, key + ".raw.nut");
        var part = Path.Combine(_folder, key + ".part.gif");
        try
        {
            if (File.Exists(gif)) return gif;
            Directory.CreateDirectory(_folder);
            var started = Stopwatch.GetTimestamp();

            // Once through the loop itself: decoded, squared and shrunk to the first step's size.
            var first = Steps[0];
            var code = await Runner(ffmpeg, RawArgs(loopPath, raw, first.Size, first.Fps), TimeSpan.FromSeconds(120), ct).ConfigureAwait(false);
            if (code != 0 || !File.Exists(raw) || new FileInfo(raw).Length == 0)
            {
                DebugLog.Write("Discord", $"No animated cover for Discord: ffmpeg could not read {Path.GetFileName(loopPath)} (exit {code}).");
                MarkUnusable(key);
                return null;
            }

            for (var i = 0; i < Steps.Length; i++)
            {
                var (size, fps, colors) = Steps[i];
                TryDelete(part);
                code = await Runner(ffmpeg, GifArgs(raw, part, size, fps, colors), TimeSpan.FromSeconds(90), ct).ConfigureAwait(false);
                if (code != 0 || !File.Exists(part)) break;
                var bytes = new FileInfo(part).Length;
                if (bytes == 0) break;
                var last = i == Steps.Length - 1;
                if (bytes > TargetBytes && !(last && bytes <= HardLimitBytes)) continue;

                File.Move(part, gif, overwrite: true);
                DebugLog.Write("Discord",
                    $"Animated cover for Discord ready: {size} px, {fps} fps, {bytes / 1024:N0} KB, made in {Stopwatch.GetElapsedTime(started).TotalSeconds:0.0} s.");
                Trim(gif);
                return gif;
            }

            DebugLog.Write("Discord",
                $"No animated cover for Discord: {Path.GetFileName(loopPath)} stays over {HardLimitBytes / 1_000_000} MB as a GIF.");
            MarkUnusable(key);
            return null;
        }
        catch (OperationCanceledException) { return null; }
        catch (Exception ex)
        {
            DebugLog.Write("Discord", $"No animated cover for Discord: {ex.Message}");
            return null;
        }
        finally
        {
            TryDelete(raw);
            TryDelete(part);
            _oneAtATime.Release();
        }
    }

    /// <summary>The loop, cropped to a centred square of <paramref name="size"/>, as a raw clip.</summary>
    internal static IReadOnlyList<string> RawArgs(string loop, string output, int size, int fps) => new[]
    {
        "-v", "error", "-nostdin", "-y", "-i", loop, "-an", "-sn",
        "-t", MaxSeconds.ToString(CultureInfo.InvariantCulture),
        "-vf", $"fps={fps},scale={size}:{size}:force_original_aspect_ratio=increase:flags=lanczos,crop={size}:{size}",
        "-c:v", "rawvideo", "-pix_fmt", "rgb24", "-f", "nut", output,
    };

    /// <summary>The raw clip as a looping GIF with its own palette (two passes in one run).</summary>
    internal static IReadOnlyList<string> GifArgs(string raw, string output, int size, int fps, int colors) => new[]
    {
        "-v", "error", "-nostdin", "-y", "-i", raw,
        "-filter_complex",
        $"[0:v]fps={fps},scale={size}:{size}:flags=lanczos,split[a][b];[a]palettegen=max_colors={colors}:stats_mode=diff[p];[b][p]paletteuse=dither=bayer:bayer_scale=4:diff_mode=rectangle",
        "-loop", "0", "-f", "gif", output,
    };

    private string? SafeFfmpeg()
    {
        try
        {
            var path = _ffmpegPath();
            return string.IsNullOrWhiteSpace(path) ? null : path;
        }
        catch { return null; }
    }

    private void MarkUnusable(string key)
    {
        try { File.WriteAllBytes(Path.Combine(_folder, key + ".none"), Array.Empty<byte>()); }
        catch { /* tried again next time, no harm */ }
    }

    /// <summary>Keeps the newest <see cref="MaxCached"/> GIFs; clears work files a crash left.</summary>
    private void Trim(string keep)
    {
        try
        {
            var dir = new DirectoryInfo(_folder);
            foreach (var stale in dir.EnumerateFiles("*.nut").Concat(dir.EnumerateFiles("*.part.gif")))
                if (stale.LastWriteTimeUtc < DateTime.UtcNow.AddMinutes(-30)) TryDelete(stale.FullName);
            var gifs = dir.EnumerateFiles("*.gif").Where(f => !f.Name.EndsWith(".part.gif", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(f => f.LastWriteTimeUtc).ToList();
            foreach (var old in gifs.Skip(MaxCached))
                if (!string.Equals(old.FullName, keep, StringComparison.OrdinalIgnoreCase)) TryDelete(old.FullName);
        }
        catch { /* housekeeping only */ }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static async Task<int> RunAsync(string exe, IReadOnlyList<string> args, TimeSpan allowed, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var process = Process.Start(psi);
        if (process is null) return -1;
        // Behind the music: the decode of a 4K loop takes every core for some seconds.
        try { process.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { /* gone already, or not allowed */ }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(allowed);
        // Both pipes are drained so a chatty ffmpeg cannot fill one and stall.
        var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
        var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            try { await Task.WhenAll(stderr, stdout).ConfigureAwait(false); } catch { }
            return process.ExitCode;
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            if (ct.IsCancellationRequested) throw;
            return -2;   // took too long
        }
    }
}

/// <summary>
/// Picks the picture a song's Discord card gets: the album cover, or the album's animated cover
/// as a GIF when "Animated Artwork on Discord" is on and the album has one. The GIF of a loop
/// takes a few seconds to make, so it is made ahead where that is known: when a loop is saved or
/// fetched (<see cref="PrepareLoop"/>) and for the next song in the queue (<see cref="Prepare"/>).
/// A loop met unprepared goes up with the still cover at once, and <see cref="AnimatedReady"/>
/// says when to send the card again.
/// </summary>
public sealed class DiscordArtworkPicker
{
    private readonly Func<bool> _animatedOn;
    private readonly Func<Models.Track, string?> _loopOf;
    private readonly Func<string?, string?> _stillUrl;
    private readonly Func<string, string?> _motionUrl;
    private readonly DiscordMotionCovers _motion;
    private readonly object _gate = new();
    private readonly HashSet<string> _making = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A loop's GIF was just made (the loop's path): the card of a song that has this
    /// loop (<see cref="LoopOf"/>) can be sent again. Raised on a worker thread.</summary>
    public event Action<string>? AnimatedReady;

    /// <param name="animatedOn">The setting.</param>
    /// <param name="loopOf">The song's animated cover file, or null (IAnimatedCoverService.Resolve).</param>
    /// <param name="stillUrl">The relay link of a cover file (LoonClient.GetArtworkUrl).</param>
    /// <param name="motionUrl">The relay link of a GIF (LoonClient.GetMotionUrl).</param>
    public DiscordArtworkPicker(Func<bool> animatedOn, Func<Models.Track, string?> loopOf,
        Func<string?, string?> stillUrl, Func<string, string?> motionUrl, DiscordMotionCovers motion)
    {
        _animatedOn = animatedOn;
        _loopOf = loopOf;
        _stillUrl = stillUrl;
        _motionUrl = motionUrl;
        _motion = motion;
    }

    /// <summary>The song's animated cover file, or null.</summary>
    public string? LoopOf(Models.Track track)
    {
        try { return _loopOf(track); }
        catch { return null; }
    }

    public string? UrlFor(Models.Track track)
    {
        if (!_animatedOn()) return _stillUrl(track.AlbumArtworkPath);

        var loop = LoopOf(track);
        if (loop is null) return _stillUrl(track.AlbumArtworkPath);

        if (_motion.TryGet(loop) is { } gif && _motionUrl(gif) is { } url) return url;

        var still = _stillUrl(track.AlbumArtworkPath);
        PrepareLoop(loop);
        return still;
    }

    /// <summary>Makes the GIF of this song's loop ahead of its turn (the next song in the queue).</summary>
    public void Prepare(Models.Track track)
    {
        if (!_animatedOn()) return;
        if (LoopOf(track) is { } loop) PrepareLoop(loop);
    }

    /// <summary>
    /// Makes the loop's GIF now, when the setting is on and it is not made yet: called when a loop
    /// is saved or fetched, so the first song played from that album has its moving cover at
    /// once instead of the still one for the seconds the GIF takes (owner 12-13).
    /// </summary>
    public void PrepareLoop(string loop)
    {
        if (!_animatedOn() || string.IsNullOrWhiteSpace(loop)) return;
        if (_motion.TryGet(loop) is not null || _motion.IsKnownUnusable(loop)) return;
        lock (_gate)
            if (!_making.Add(loop)) return;   // being made already (a seek or a pause asked again)
        _ = Task.Run(async () =>
        {
            string? gif = null;
            try { gif = await _motion.EnsureAsync(loop).ConfigureAwait(false); }
            catch { /* the still cover stays */ }
            finally { lock (_gate) _making.Remove(loop); }
            if (gif is null) return;
            try { AnimatedReady?.Invoke(loop); }
            catch (Exception ex) { Debug.WriteLine($"[Discord] AnimatedReady handler: {ex.Message}"); }
        });
    }
}
