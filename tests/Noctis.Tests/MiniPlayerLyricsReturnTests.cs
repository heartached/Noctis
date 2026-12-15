using Avalonia.Headless.XUnit;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;
using static Noctis.Tests.MiniPlayerFullArtworkTests;

namespace Noctis.Tests;

/// <summary>
/// Hide Lyrics glides the window back to the exact size the card had (the pre-lyrics capture),
/// but the form was still picked per frame from the size with the LYRICS form's resize band,
/// which reaches down to 530 wide. A card or tall card between 530 and 549 wide (its own band
/// keeps it short of the split up to 549) came back at its size and stayed the lyrics split,
/// and the menu still said Hide Lyrics.
/// </summary>
[Collection("MetadataServiceStatics")]
public class MiniPlayerLyricsReturnTests
{
    [AvaloniaTheory]
    [InlineData(545, 600, MiniPlayerForm.Card)]
    [InlineData(549, 840, MiniPlayerForm.LargeIcon)]
    public async Task HideLyrics_LandsOnTheFormItCameFrom_AtItsSize(double w, double h, MiniPlayerForm form)
    {
        var vm = MakeViewModel();
        var win = new MiniPlayerWindow { DataContext = vm, Width = w, Height = h };
        win.Show();
        await PumpFor(250);
        try
        {
            Assert.Equal(form, vm.Form);

            vm.ToggleLyricsFormCommand.Execute(null);
            var (lw, lh) = MiniPlayerViewModel.CanonicalSize(MiniPlayerForm.Lyrics);
            await Landed(() => vm.Form == MiniPlayerForm.Lyrics && SizeIs(win, lw, lh));
            Assert.Equal(MiniPlayerForm.Lyrics, vm.Form);

            vm.ToggleLyricsFormCommand.Execute(null);
            await Landed(() => SizeIs(win, w, h));
            Assert.True(SizeIs(win, w, h), $"was {win.Width}x{win.Height}");
            Assert.Equal(form, vm.Form);
        }
        finally { win.Close(); }
    }
}
