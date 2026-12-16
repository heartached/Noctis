using System.Threading;
using Avalonia.Threading;
using Noctis.Services;
using Noctis.Services.YouTube;

namespace Noctis.ViewModels;

/// <summary>
/// 12-16 (owner: "the music video from youtube is very behind compared to the track's audio"):
/// an official video often has an intro (Drake's 5:10 video against the 3:43 song), and played
/// position for position its picture runs that far behind the music. The song's YouTube video
/// (a stream or its saved copy) is lined up with the song by their sound once, in the background
/// (<see cref="MusicVideoAligner"/>), and the offset found is kept on the song's choice like the
/// ⋯ menu's Video offset. An offset the user set there always wins and is never touched; an
/// unsure line-up changes nothing; a pause in the middle of the video (a skit) cannot be
/// followed by one offset, and is only logged.
/// </summary>
public partial class PlayerViewModel
{
    private CancellationTokenSource? _alignCts;
    private (Guid Track, string Video)? _alignFor;

    /// <summary>The last line-up (tests await it).</summary>
    internal Task MusicVideoAlignTask { get; private set; } = Task.CompletedTask;

    /// <summary>Wait after the video shows before the line-up starts: the video's own start
    /// comes first (tests set it to zero).</summary>
    internal TimeSpan MusicVideoAlignDelay { get; set; } = TimeSpan.FromSeconds(4);

    /// <summary>Called whenever the video on screen may have changed (RefreshMusicVideoOffset): the
    /// song's YouTube video <paramref name="videoId"/> (or null) is lined up once if it needs it.</summary>
    private void MaybeAlignMusicVideo(string? videoId)
    {
        var track = CurrentTrack;
        (Guid, string)? key = videoId != null && track != null ? (track.Id, videoId) : null;
        if (key == _alignFor) return;
        _alignCts?.Cancel();
        _alignCts?.Dispose();
        _alignCts = null;
        _alignFor = key;
        if (key is null || track is null || videoId is null) return;
        var service = _musicVideoStreams;
        if (service?.Aligner is not { } aligner || track.IsRemoteStream || string.IsNullOrEmpty(track.FilePath)) return;
        if (service.GetChoice(track) is not { } choice || !string.Equals(choice.VideoId, videoId, StringComparison.Ordinal)
            || !choice.NeedsAlignment)
            return;
        // YouTube asked for a bot check: no extra run now; the next time the video shows, it tries.
        if (service.IsCoolingDown || !aligner.IsAvailable)
        {
            _alignFor = null;
            return;
        }
        var cts = new CancellationTokenSource();
        _alignCts = cts;
        MusicVideoAlignTask = AlignMusicVideoAsync(service, aligner, track, videoId, cts.Token);
    }

    private async Task AlignMusicVideoAsync(MusicVideoStreamService service, MusicVideoAligner aligner, Models.Track track, string videoId, CancellationToken ct)
    {
        MusicVideoAlignResult? result;
        try
        {
            if (MusicVideoAlignDelay > TimeSpan.Zero) await Task.Delay(MusicVideoAlignDelay, ct);
            result = await Task.Run(() => aligner.AlignAsync(track.FilePath, videoId, MaxMusicVideoOffsetMs, ct), ct);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex)
        {
            DebugLogger.Warn(DebugLogger.Category.Playback, "MusicVideo.AlignFailed", ex.Message);
            return;
        }
        // Not measured (offline, no ffmpeg, a decode failed): nothing kept, a later play tries again.
        if (result is null || ct.IsCancellationRequested) return;
        int? offset = result.IsConfident ? Math.Clamp(result.OffsetMs, -MaxMusicVideoOffsetMs, MaxMusicVideoOffsetMs) : null;
        if (result.IsConfident && result.Agreement < 0.9)
            DebugLogger.Info(DebugLogger.Category.Playback, "MusicVideo.AlignPartly",
                $"{videoId}: the offset fits {result.Agreement:P0} of the song (a pause or a cut inside the video)");
        var applied = service.Store.SetAlignedOffset(track.Id, videoId, offset);
        void Apply()
        {
            if (CurrentTrack?.Id != track.Id) return;
            RefreshMusicVideoOffset();
            if (applied && offset is not 0 && IsLyricsPageActive && MusicVideoOffsetMs == offset)
                ShowToast(Localization.Loc.T("MusicVideo.AlignedToast"), MusicVideoOffsetText);
        }
        if (Dispatcher.UIThread.CheckAccess()) Apply();
        else Dispatcher.UIThread.Post(Apply);
    }
}
