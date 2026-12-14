using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Noctis.Models;

namespace Noctis.Mobile.ViewModels;

/// <summary>
/// The album page's animated cover (<see cref="MotionPath"/>; null = the still cover): the same
/// loop Now Playing plays (ShellViewModel.AnimatedCoverSource: chosen on the phone, cover.mp4
/// beside the songs, the computer's, or Apple Music's), looked up while the page is on top with
/// Animated Covers on, as the desktop fetches on opening an album; a lookup still running when
/// another page covers it or it closes is cancelled. The view decides when the video may show.
/// </summary>
public sealed partial class AlbumPageViewModel
{
    /// <summary>The loop for the header (file path or content:// URI), or null.</summary>
    [ObservableProperty] private string? _motionPath;

    private CancellationTokenSource? _motionLookup;
    private bool _motionLookedUp;
    private AnimatedCoversSetting _motionLookedUpWith;

    /// <summary>The lookup in flight (tests await it).</summary>
    internal Task MotionLookup { get; private set; } = Task.CompletedTask;

    /// <summary>The page is the one on top.</summary>
    internal bool IsOnTop => ReferenceEquals(Shell.CurrentPage, this);

    private void OnMotionShellChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ShellViewModel.CurrentPage) or nameof(ShellViewModel.AnimatedCovers))
            RefreshMotion();
    }

    private void OnAnimatedCoverChosen(Guid album)
    {
        if (album != AlbumId) return;
        CancelMotion();
        _motionLookedUp = false;
        MotionPath = null;
        RefreshMotion();
    }

    /// <summary>Looks the album's loop up when the page is on top and the setting allows; again
    /// when the setting changes, or when the page comes back on top after nothing was found.</summary>
    internal void RefreshMotion()
    {
        var setting = Shell.AnimatedCovers;
        if (Shell.AnimatedCoverSource is not { } source || setting == AnimatedCoversSetting.Off)
        {
            CancelMotion();
            _motionLookedUp = false;
            MotionPath = null;
            return;
        }
        if (!IsOnTop)
        {
            CancelMotion();   // left: stop asking, as the desktop's album page does
            return;
        }
        if (_motionLookedUp && setting == _motionLookedUpWith && (MotionPath is not null || _motionLookup is not null)) return;
        if (MotionTrack() is not { } track) return;
        CancelMotion();
        _motionLookedUp = true;
        _motionLookedUpWith = setting;
        var cts = _motionLookup = new CancellationTokenSource();
        MotionLookup = LookUpMotionAsync(source, track, setting, cts);
    }

    /// <summary>The song the album is looked up by: one of its own with the album's cover file
    /// (the one Apple's covers are compared with) when there is one.</summary>
    private Track? MotionTrack()
    {
        var own = Album.Tracks.Where(t => t.AlbumId == AlbumId).ToList();
        return own.FirstOrDefault(t => t.HasAlbumArt) ?? own.FirstOrDefault() ?? Album.EditionTracks.FirstOrDefault();
    }

    private async Task LookUpMotionAsync(Mobile.Services.AnimatedCoverSource source, Track track, AnimatedCoversSetting setting,
        CancellationTokenSource cts)
    {
        var path = await source.ResolveAsync(track, setting, cts.Token);
        // Ended: no longer running (NowPlayingMotion's rule); shown unless it was called off.
        if (ReferenceEquals(_motionLookup, cts)) _motionLookup = null;
        if (!cts.IsCancellationRequested) MotionPath = path;
    }

    /// <summary>Calls off the lookup in flight; one called off before its answer is asked again
    /// when the page is back on top.</summary>
    private void CancelMotion()
    {
        if (_motionLookup is not { } running) return;
        running.Cancel();
        _motionLookup = null;
        _motionLookedUp = false;
    }

    private void CloseMotion()
    {
        CancelMotion();
        Shell.PropertyChanged -= OnMotionShellChanged;
        Shell.AnimatedCoverChosen -= OnAnimatedCoverChosen;
    }
}
