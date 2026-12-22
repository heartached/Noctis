using System.Diagnostics;
using Noctis.Models;
using Noctis.Services.YouTube;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// How long a song's FIRST automatic music video lookup takes, step by step (Discord 12-18:
/// "youtube background video loading times are way slower now at first"): the search, each page
/// read, each storyboard sheet and the stream address, timed through the app's own service with
/// nothing remembered. Explicit only (network): NOCTIS_MV_LIVE=1, yt-dlp from NOCTIS_YTDLP or
/// PATH; the lines also go to NOCTIS_MEMORY_OUT when set.
/// </summary>
public class MusicVideoFirstLookupTimingProbe
{
    private readonly ITestOutputHelper _o;
    public MusicVideoFirstLookupTimingProbe(ITestOutputHelper o) => _o = o;

    private void Log(string line)
    {
        _o.WriteLine(line);
        var path = Environment.GetEnvironmentVariable("NOCTIS_MEMORY_OUT");
        if (!string.IsNullOrEmpty(path)) File.AppendAllText(path, line + Environment.NewLine);
    }

    private sealed class Timed : IYouTubeVideoSource
    {
        private readonly IYouTubeVideoSource _inner;
        private readonly Stopwatch _clock;
        private readonly Action<string> _log;
        public Timed(IYouTubeVideoSource inner, Stopwatch clock, Action<string> log) => (_inner, _clock, _log) = (inner, clock, log);
        public bool IsAvailable => _inner.IsAvailable;

        private async Task<T> Run<T>(string what, Func<Task<T>> call)
        {
            var from = _clock.Elapsed.TotalSeconds;
            try { return await call(); }
            finally { _log($"    {from,6:0.00} -> {_clock.Elapsed.TotalSeconds,6:0.00} s  ({_clock.Elapsed.TotalSeconds - from:0.00} s)  {what}"); }
        }

        public Task<IReadOnlyList<YouTubeVideoInfo>> SearchAsync(string query, int count, CancellationToken ct) =>
            Run("search", () => _inner.SearchAsync(query, count, ct));
        public Task<YouTubeVideoInfo?> GetInfoAsync(string url, CancellationToken ct) =>
            Run("page read " + url[^11..], () => _inner.GetInfoAsync(url, ct));
        public Task<string> ResolveStreamUrlAsync(string videoId, int maxHeight, CancellationToken ct) =>
            Run("stream address " + videoId, () => _inner.ResolveStreamUrlAsync(videoId, maxHeight, ct));
        public Task<string?> ResolveAudioUrlAsync(string videoId, CancellationToken ct) => _inner.ResolveAudioUrlAsync(videoId, ct);
        public Task<byte[]?> GetStoryboardSheetAsync(string url, CancellationToken ct) =>
            Run("storyboard sheet", () => _inner.GetStoryboardSheetAsync(url, ct));
    }

    [Fact]
    public async Task FirstLookup_StepByStep()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("NOCTIS_MV_LIVE") == "1", "set NOCTIS_MV_LIVE=1 (network)");
        var exe = Environment.GetEnvironmentVariable("NOCTIS_YTDLP") ?? "";
        var dir = Path.Combine(Path.GetTempPath(), "noctis-mv-timing-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using var http = new HttpClient();
            var tool = new YtDlpTool(http, dir, () => exe);
            foreach (var (artist, title, seconds, _) in MusicVideoMatcherLiveProbe.Songs.Take(2))
            {
                var clock = Stopwatch.StartNew();
                var service = new MusicVideoStreamService(new Timed(tool, clock, Log),
                    new MusicVideoChoiceStore(Path.Combine(dir, Guid.NewGuid().ToString("N") + ".json")));
                var track = new Track { Artist = artist, Title = title, Duration = TimeSpan.FromSeconds(seconds) };
                Log($"{artist} - {title}");
                var found = await service.LookUpForTrackAsync(track, autoFind: true, CancellationToken.None);
                Log($"    total {clock.Elapsed.TotalSeconds:0.00} s  -> {found.Stream?.VideoId ?? "no video"} {found.Failure}");
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }
}
