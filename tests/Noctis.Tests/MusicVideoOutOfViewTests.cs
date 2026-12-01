using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Noctis.Controls;
using Noctis.Helpers;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Discord 12-01 (Halil: "pause rendering when unfocused"; lead: minimized, hidden or under the
/// Settings sheet must cost almost nothing). Measured before the fix (Release, left monitor, a
/// 1080p YouTube stream behind the lyrics): under the Settings sheet the music video kept playing
/// at 25 fps and the process took ~100 % of a core; minimized, the held player was re-seeked
/// after the song every ~2 s. A synced clip out of view now holds, stops following the song,
/// and starts only once it can be seen. Decoder-free (SkipDecoderForTests counts the starts).
/// </summary>
public class MusicVideoOutOfViewTests
{
    private static (Window Win, Panel Host, VideoBackdrop Video) Page(bool synced)
    {
        var video = new VideoBackdrop { SyncPosition = synced ? TimeSpan.FromSeconds(5) : null };
        var host = new Panel();
        host.Children.Add(video);
        var win = new Window { Width = 320, Height = 180, Content = host };
        win.Show();
        Dispatcher.UIThread.RunJobs();
        return (win, host, video);
    }

    [AvaloniaFact]
    public void UnderTheSettingsSheet_ASyncedClipDoesNotStart_UntilItCanBeSeen()
    {
        VideoBackdrop.SkipDecoderForTests = true;
        var (win, host, video) = Page(synced: true);
        try
        {
            var before = VideoBackdrop.ActiveCount;
            SheetCover.Set(host, true);
            Assert.True(video.IsOutOfView);
            video.Source = Path.GetTempFileName(); // a track change under the sheet
            Assert.Equal(before, VideoBackdrop.ActiveCount);
            Assert.True(video.IsParked);

            SheetCover.Set(host, false);
            Assert.False(video.IsOutOfView);
            Assert.Equal(before + 1, VideoBackdrop.ActiveCount);
            Assert.False(video.IsParked);
        }
        finally
        {
            SheetCover.Set(host, false);
            win.Close();
            VideoBackdrop.SkipDecoderForTests = false;
        }
    }

    [AvaloniaFact]
    public void AFreeRunningBackdrop_StillStartsHeld_AsBefore()
    {
        VideoBackdrop.SkipDecoderForTests = true;
        var (win, host, video) = Page(synced: false);
        try
        {
            var before = VideoBackdrop.ActiveCount;
            SheetCover.Set(host, true);
            video.Source = Path.GetTempFileName();
            Assert.Equal(before + 1, VideoBackdrop.ActiveCount);
            Assert.True(video.IsHeld);
            Assert.False(video.IsParked);
        }
        finally
        {
            SheetCover.Set(host, false);
            win.Close();
            VideoBackdrop.SkipDecoderForTests = false;
        }
    }

    [AvaloniaFact]
    public void InTheBackground_HoldsOnlyWhenTheSettingSaysSo()
    {
        VideoBackdrop.SkipDecoderForTests = true;
        var (win, _, video) = Page(synced: true);
        try
        {
            win.Activate();
            Dispatcher.UIThread.RunJobs();
            Assert.True(win.IsActive);
            video.PauseInBackground = true;
            Assert.False(video.IsHeld); // in front: plays
            // Another app comes to the front: Noctis is in the background.
            video.SetWindowActiveForTests(false);
            Assert.True(video.IsOutOfView);
            Assert.True(video.IsHeld);
            video.PauseInBackground = false; // the default: plays on in the background
            Assert.False(video.IsHeld);
            video.SetWindowActiveForTests(true);
        }
        finally
        {
            win.Close();
            VideoBackdrop.SkipDecoderForTests = false;
        }
    }
}
