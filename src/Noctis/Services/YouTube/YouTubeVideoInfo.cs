using System.Globalization;

namespace Noctis.Services.YouTube;

/// <summary>One YouTube video as yt-dlp describes it (a search result or a pasted link).</summary>
public sealed record YouTubeVideoInfo(
    string Id,
    string Title,
    string? Channel,
    double? DurationSeconds,
    long? ViewCount = null,
    bool ChannelVerified = false,
    YouTubeStoryboard? Storyboard = null)
{
    public string WatchUrl => YouTubeLinks.WatchUrl(Id);
    public string ThumbnailUrl => YouTubeLinks.ThumbnailUrl(Id);

    /// <summary>"3:34" / "1:02:10"; empty when YouTube gave no length.</summary>
    public string DurationText => FormatDuration(DurationSeconds);

    /// <summary>"Rick Astley · 3:34".</summary>
    public string Detail => string.Join(" · ", new[] { Channel, DurationText }.Where(s => !string.IsNullOrWhiteSpace(s)));

    public static string FormatDuration(double? seconds)
    {
        if (seconds is not > 0) return string.Empty;
        var t = TimeSpan.FromSeconds(Math.Round(seconds.Value));
        return t.TotalHours >= 1
            ? t.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture)
            : t.ToString(@"m\:ss", CultureInfo.InvariantCulture);
    }
}

/// <summary>
/// YouTube's storyboard of a video (GitHub #307): the small preview pictures yt-dlp lists among a
/// video page's formats ("storyboard", sb0..sb3), cut from sprite sheets of
/// <see cref="Rows"/> x <see cref="Columns"/> tiles. Only the smallest one is kept: one sheet of
/// 48 x 27 tiles covers a song-length video. Null on a <see cref="YouTubeVideoInfo"/> when the
/// JSON had no formats (a flat search result); <see cref="None"/> when the page listed formats
/// but no storyboard.
/// </summary>
public sealed record YouTubeStoryboard(int TileWidth, int TileHeight, int Rows, int Columns, double Fps, IReadOnlyList<YouTubeStoryboardSheet> Sheets)
{
    public static readonly YouTubeStoryboard None = new(0, 0, 0, 0, 0, Array.Empty<YouTubeStoryboardSheet>());

    /// <summary>The tiles of <paramref name="sheet"/> that are pictures: the last sheet of a
    /// video is filled only up to its end (the rest is blank).</summary>
    public int RealTiles(YouTubeStoryboardSheet sheet)
    {
        var all = Rows * Columns;
        if (Fps <= 0 || sheet.DurationSeconds is not > 0) return all;
        return Math.Clamp((int)Math.Ceiling(sheet.DurationSeconds.Value * Fps - 0.01), 0, all);
    }
}

/// <summary>One sprite sheet of a <see cref="YouTubeStoryboard"/>: its address and the stretch of the video it covers.</summary>
public sealed record YouTubeStoryboardSheet(string Url, double? DurationSeconds);

/// <summary>What the lyrics page's music video streaming needs from yt-dlp (a seam for tests).</summary>
public interface IYouTubeVideoSource
{
    /// <summary>yt-dlp can be run (a user-set, app-installed or PATH copy).</summary>
    bool IsAvailable { get; }

    Task<IReadOnlyList<YouTubeVideoInfo>> SearchAsync(string query, int count, CancellationToken ct);

    /// <summary>Details of one video by link; null when yt-dlp found nothing.</summary>
    Task<YouTubeVideoInfo?> GetInfoAsync(string url, CancellationToken ct);

    /// <summary>A playable video-only stream URL for the id (expires after some hours).</summary>
    Task<string> ResolveStreamUrlAsync(string videoId, int maxHeight, CancellationToken ct);

    /// <summary>The address of the video's smallest audio-only stream (12-16: the music video is
    /// lined up with the song by its sound), or null when there is none or it cannot be had.</summary>
    Task<string?> ResolveAudioUrlAsync(string videoId, CancellationToken ct) => Task.FromResult<string?>(null);

    /// <summary>One storyboard sheet's image bytes (<see cref="YouTubeStoryboardSheet.Url"/>), or
    /// null when it could not be had. Never throws except for cancellation. Without it the still
    /// picture check (#307) says Unknown and the match stays as before.</summary>
    Task<byte[]?> GetStoryboardSheetAsync(string url, CancellationToken ct) => Task.FromResult<byte[]?>(null);
}
