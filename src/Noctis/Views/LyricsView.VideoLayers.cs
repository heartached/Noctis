using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Noctis.Controls;
using Noctis.ViewModels;

namespace Noctis.Views;

/// <summary>
/// The video layers over the flowing background (Discord 11-29, Halil: "the MV should always
/// override the flowing lyrics background, the two seem like they clash sometimes").
/// <para>
/// The flowing layer used to be parked the moment a video layer was switched on, before that
/// video had a picture: a stream takes one to six seconds to open, so the page went from the
/// moving cover to a still, darker cover (the video layer's scrim with nothing under it) and
/// then cut to the video; a failed or refreshed stream and every track change went through the
/// same still state the other way. A music video in the cover slot left the flowing layer
/// running under it the whole song.
/// </para>
/// <para>
/// Now a video layer covers the page only once its first frame is on screen: its picture and
/// scrim fade in together over the still-moving background, and when the fade is done the
/// flowing layer is parked (no frame loop, not visible). When the video goes (stream failed,
/// track change, Audio side), the flowing layer comes back at once under it. The full-size
/// player is opaque, so it parks the flowing layer at once.
/// </para>
/// </summary>
public partial class LyricsView
{
    /// <summary>How long a video layer takes to fade in over the background.</summary>
    internal static readonly TimeSpan VideoFadeIn = TimeSpan.FromMilliseconds(320);

    /// <summary>A video layer is fully faded in: the flowing layer under it is parked.</summary>
    private bool _videoCovers;
    /// <summary>A fade-in is running; when it ends the flowing layer parks.</summary>
    private bool _videoCoverPending;
    private int _videoCoverGeneration;
    private bool _mediaLayerShown, _musicVideoLayerShown;
    /// <summary>Between attach and detach: a video torn down by the detach must not wake the flow.</summary>
    private bool _pageAttached;

    /// <summary>A video layer covers the page now (tests).</summary>
    internal bool VideoCoversPage => _videoCovers;

    private void HookVideoLayers()
    {
        // Nothing of a video layer shows before its first frame (see SyncVideoCover).
        LyricsMediaBackdrop.Opacity = 0;
        MusicVideoBackdropLayer.Opacity = 0;
        foreach (var layer in new[] { MediaBackdrop, MusicVideoBackdrop, MusicVideo, MusicVideoFullSize })
            layer.PropertyChanged += OnVideoLayerPropertyChanged;
    }

    private void OnVideoLayerPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != VideoBackdrop.HasFrameProperty || !_pageAttached) return;
        if (DataContext is LyricsViewModel vm) UpdateFlowAnimationState(vm);
        if (!ReferenceEquals(sender, MediaBackdrop)) SyncMusicVideoPictured();
    }

    /// <summary>
    /// Shows the video layers that have a picture and says whether one covers the page, so the
    /// flowing layer under it must be parked. Starts the fade-in of a layer whose first frame
    /// just landed; the flowing layer parks when that fade is over (it keeps moving under the
    /// fading picture, so nothing jumps).
    /// </summary>
    private bool SyncVideoCover(PlayerViewModel player)
    {
        var mediaFramed = player.ShowsLyricsBackgroundMedia && MediaBackdrop.HasFrame;
        var behindFramed = player.ShowsMusicVideoBackdrop && MusicVideoBackdrop.HasFrame;
        var coverFramed = player.ShowsMusicVideoInCover && MusicVideo.HasFrame;
        var animate = _pageAttached && VisualRoot != null;
        ShowVideoLayer(LyricsMediaBackdrop, ref _mediaLayerShown, mediaFramed, animate);
        ShowVideoLayer(MusicVideoBackdropLayer, ref _musicVideoLayerShown, behindFramed, animate);
        // The island now lies over the video, not the cover's tint (LyricsViewModel.IslandBackdropColor).
        if (DataContext is LyricsViewModel vm) vm.VideoCoversPage = mediaFramed || behindFramed;

        var opaque = player.ShowsMusicVideoFullSize;
        if (!opaque && !mediaFramed && !behindFramed && !coverFramed)
        {
            _videoCoverGeneration++;
            _videoCoverPending = false;
            _videoCovers = false;
            return false;
        }
        if (_videoCovers) return true;
        if (opaque || !animate)
        {
            _videoCoverGeneration++;
            _videoCoverPending = false;
            _videoCovers = true;
            return true;
        }
        if (_videoCoverPending) return false;
        _videoCoverPending = true;
        var generation = _videoCoverGeneration;
        DispatcherTimer.RunOnce(() =>
        {
            if (generation != _videoCoverGeneration || !_videoCoverPending) return;
            _videoCoverPending = false;
            _videoCovers = true;
            if (_pageAttached && DataContext is LyricsViewModel vm) UpdateFlowAnimationState(vm);
        }, VideoFadeIn);
        return false;
    }

    /// <summary>Fades a video layer in with its first frame; out at once (its frame is gone).</summary>
    private static void ShowVideoLayer(Control layer, ref bool shown, bool show, bool animate)
    {
        if (shown == show) return;
        shown = show;
        FadeTo(layer, show ? 1 : 0, show && animate ? VideoFadeIn : TimeSpan.Zero);
    }

    /// <summary>The page left the screen: the next visit starts with no video layer shown.</summary>
    private void ResetVideoCover()
    {
        _videoCoverGeneration++;
        _videoCoverPending = false;
        _videoCovers = false;
        ShowVideoLayer(LyricsMediaBackdrop, ref _mediaLayerShown, false, false);
        ShowVideoLayer(MusicVideoBackdropLayer, ref _musicVideoLayerShown, false, false);
    }
}
