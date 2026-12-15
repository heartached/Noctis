using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Discord 12-10 (jfoifs): show which device the sound comes out of (the speakers, a USB DAC).
/// The name sits under "Volume" in the island's volume tip and last in the lyrics page's
/// quality tip; nothing shows while it is not known.
/// </summary>
public class OutputDeviceNameTests
{
    [Theory]
    [InlineData("alsa_output.usb-dac", "USB Audio DAC")]
    [InlineData("alsa_output.pci", "Built-in Audio Analog Stereo")]
    public void VlcDevice_IsNamedByTheDescriptionListedForItsId(string current, string expected)
    {
        var devices = new (string?, string?)[]
        {
            ("alsa_output.pci", " Built-in Audio Analog Stereo "),
            ("alsa_output.usb-dac", "USB Audio DAC"),
        };
        Assert.Equal(expected, VlcAudioPlayer.PickVlcOutputDeviceName(current, devices));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-listed")]
    [InlineData("blank")]
    public void VlcDevice_NotKnownYet_OrUnlisted_HasNoName(string? current)
    {
        var devices = new (string?, string?)[] { ("alsa_output.pci", "Built-in Audio"), ("blank", "  "), (null, "x") };
        Assert.Null(VlcAudioPlayer.PickVlcOutputDeviceName(current, devices));
    }

    private static async Task<string> NameAfterRefreshAsync(PlayerViewModel player)
    {
        player.RefreshOutputDeviceName();
        // The query runs on a worker and posts back.
        for (var i = 0; i < 200; i++)
        {
            await Task.Delay(10);
            Dispatcher.UIThread.RunJobs();
        }
        return player.OutputDeviceName;
    }

    [AvaloniaFact]
    public async Task ThePlayer_PublishesTheDeviceName_AndTheVolumeTipShowsItUnderVolume()
    {
        var audio = new FakeAudioPlayer { OutputDeviceName = "Speakers (USB Audio DAC)" };
        var player = new PlayerViewModel(audio, new FakeLibraryService(), new TestPersistenceService(), new FakeAnimatedCoverService());
        Assert.Equal("", player.OutputDeviceName);

        Assert.Equal("Speakers (USB Audio DAC)", await NameAfterRefreshAsync(player));

        var bar = new PlaybackBarView { DataContext = player, CompactWhenLyricsPageActive = false };
        var win = new Window { Width = 900, Height = 200, Content = bar };
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();
            var button = bar.FindControl<Button>("VolumeButton")!;
            var tip = Assert.IsType<StackPanel>(ToolTip.GetTip(button));
            var lines = tip.Children.OfType<TextBlock>().ToList();
            tip.DataContext = player; // a tip not yet opened has no parent to inherit from
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(Noctis.Localization.Loc.T("PlaybackBar.VolumeTip"), lines[0].Text);
            Assert.Equal("Speakers (USB Audio DAC)", lines[1].Text);
            Assert.True(lines[1].IsVisible);
            // The button is still called "Volume" for a screen reader.
            Assert.Equal(Noctis.Localization.Loc.T("PlaybackBar.VolumeTip"), Avalonia.Automation.AutomationProperties.GetName(button));

            // Unknown (nothing played yet on Linux, no device): the second line goes.
            audio.OutputDeviceName = null;
            Assert.Equal("", await NameAfterRefreshAsync(player));
            Assert.False(lines[1].IsVisible);
        }
        finally
        {
            win.Close();
        }
    }
}
