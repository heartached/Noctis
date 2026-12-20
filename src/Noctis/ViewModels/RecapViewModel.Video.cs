using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Noctis.Helpers;
using Noctis.Localization;
using Noctis.Services;

namespace Noctis.ViewModels;

// "Save video": the whole story as an MP4 through RecapVideo (the same painter and timeline as
// on screen), with the songs' parts ("Save video") or none ("Save video without music", 12-20:
// two items of the Share menu in place of a remembered switch). Kept apart from the playing and
// audio code.
public partial class RecapViewModel
{
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsVideoIdle))] private bool _isSavingVideo;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(VideoProgressText))] private int _videoPercent;
    /// <summary>After an export: Saved / Cancelled / the error; also the ffmpeg-missing words.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasVideoStatus), nameof(StatusLine), nameof(HasStatusLine))] private string _videoStatus = string.Empty;
    /// <summary>The file just saved (the "Open folder" link shows while it is set).</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanOpenVideoFolder))] private string? _savedVideoPath;

    public bool IsVideoIdle => !IsSavingVideo;
    public bool HasVideoStatus => VideoStatus.Length > 0;
    public bool CanOpenVideoFolder => SavedVideoPath != null;
    /// <summary>The one quiet line above the bottom-right corner: the newest of an image's and a video's words.</summary>
    public string StatusLine => VideoStatus.Length > 0 ? VideoStatus : StatusText;
    public bool HasStatusLine => StatusLine.Length > 0;
    public string VideoProgressText => Loc.T("ShareLyrics.Saving", VideoPercent);
    /// <summary>The end card's painted Save video button is lit (not while one is being made).</summary>
    public bool CanSaveVideo => CanExport && !IsSavingVideo;

    /// <summary>Where ffmpeg is (Settings › Advanced, or found next to the app / on PATH); tests replace it.</summary>
    internal Func<string?> FindFfmpeg { get; set; } = () => App.Services?.GetService<IAudioConverterService>()?.GetFfmpegPath();
    internal Func<string?, Task<RecapFfmpegState>> CheckFfmpeg { get; set; } = path => RecapVideo.CheckFfmpegAsync(path);
    internal RecapVideo VideoExporter { get; set; } = new();

    private CancellationTokenSource? _videoCts;

    /// <summary>"Afterglow 2026.mp4": the feature's name and the period, safe for a file name.</summary>
    public string VideoFileName => Safe(Assets?.Texts.Label ?? Title) + ".mp4";

    // One status line at a time: a video's words replace an image's.
    partial void OnVideoStatusChanged(string value)
    {
        if (value.Length > 0) StatusText = string.Empty;
    }

    partial void OnIsSavingVideoChanged(bool value)
    {
        OnPropertyChanged(nameof(CanSaveVideo));
        // The end card's painted button dims / lights: draw again.
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Null when ffmpeg can make the video; otherwise the words that say why not and
    /// where to set it (Settings › Advanced › Helper programs), also shown under the button.</summary>
    public async Task<string?> CheckVideoToolAsync()
    {
        var state = await CheckFfmpeg(FindFfmpeg());
        var problem = state switch
        {
            RecapFfmpegState.Missing => Loc.T("Recap.NoFfmpeg"),
            RecapFfmpegState.TooOld => Loc.T("Recap.FfmpegTooOld"),
            _ => null,
        };
        if (problem != null)
        {
            VideoStatus = problem;
            SavedVideoPath = null;
        }
        return problem;
    }

    /// <summary>
    /// Makes the video at <paramref name="path"/>: the story as shown (its period, language and
    /// data), the progress counting to 100; Cancel, closing the pop-up and every failure leave no
    /// file behind. The story on screen goes on meanwhile.
    /// </summary>
    public async Task SaveVideoAsync(string path, bool withMusic = true)
    {
        if (IsSavingVideo || Assets is not { Story.IsEnough: true } assets) return;
        if (await CheckVideoToolAsync() != null) return;
        var ffmpeg = FindFfmpeg()!;
        if (IsSavingVideo || _disposed || !assets.TryRetain()) return;

        var cts = new CancellationTokenSource();
        _videoCts = cts;
        VideoStatus = string.Empty;
        SavedVideoPath = null;
        VideoPercent = 0;
        IsSavingVideo = true;
        try
        {
            var progress = new Progress<int>(p =>
            {
                if (ReferenceEquals(_videoCts, cts) && !cts.IsCancellationRequested && p > VideoPercent) VideoPercent = p;
            });
            var result = await VideoExporter.ExportAsync(assets, ffmpeg, path, withMusic, progress, cts.Token);
            switch (result.Outcome)
            {
                case RecapVideoOutcome.Saved:
                    VideoPercent = 100;
                    VideoStatus = Loc.T("ShareLyrics.Saved");
                    SavedVideoPath = path;
                    break;
                case RecapVideoOutcome.Cancelled:
                    VideoStatus = Loc.T("ShareLyrics.Cancelled");
                    break;
                default:
                    VideoStatus = Loc.T("Recap.VideoFailed", result.Error);
                    break;
            }
        }
        finally
        {
            assets.Release();
            if (ReferenceEquals(_videoCts, cts)) _videoCts = null;
            cts.Dispose();
            IsSavingVideo = false;
        }
    }

    /// <summary>Stops the video being made (its Cancel, and closing the pop-up).</summary>
    [RelayCommand]
    public void CancelVideo()
    {
        try { _videoCts?.Cancel(); } catch (ObjectDisposedException) { }
    }

    [RelayCommand]
    private void OpenVideoFolder()
    {
        if (SavedVideoPath is { } path) PlatformHelper.ShowInFileManager(path);
    }
}
