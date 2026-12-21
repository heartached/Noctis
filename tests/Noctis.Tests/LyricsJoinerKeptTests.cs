using System.Linq;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Noctis.Models;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Persian writes a ZERO WIDTH NON-JOINER (U+200C) inside words ("می‌خواهم"); emoji sequences and
/// Arabic-script text need the ZERO WIDTH JOINER (U+200D). The lyrics' display clean-up
/// (LyricsTextHelper.CleanDisplayText) dropped both with the real junk (U+200B, BOM), so the
/// Plain tab, the synced lines and the share card showed the word glued ("میخواهم") and the
/// family emoji fell apart. Each surface is read through its real loading path.
/// </summary>
public class LyricsJoinerKeptTests
{
    private const string Persian = "می\u200Cخواهم تو را";               // ZWNJ inside the first word
    private const string Family = "Family \U0001F468\u200D\U0001F469\u200D\U0001F467";   // ZWJ sequence

    [AvaloniaFact]
    public async Task PlainTab_KeepsTheJoiners_AndStillDropsTheJunk()
    {
        using var l = await LongLyricsWindowTests.LoadSidecar(
            Persian + "\n" + Family + "\nleave\u200Bher\uFEFF");
        Assert.False(l.Vm.IsSynced);
        var rows = l.Vm.UnsyncedLines.Select(x => x.Text).ToList();
        Assert.Equal(Persian, rows[0]);
        Assert.Equal(Family, rows[1]);
        Assert.Equal("leaveher", rows[2]);
    }

    [AvaloniaFact]
    public async Task SyncedLines_KeepTheJoiners_AndStillDropTheJunk()
    {
        using var l = await LongLyricsWindowTests.LoadSidecar(
            "[00:01.00]" + Persian + "\n[00:03.00]" + Family + "\n[00:05.00]leave\u200Bher\uFEFF");
        Assert.True(l.Vm.IsSynced);
        var lines = l.Vm.LyricLines.Where(x => x.Timestamp.HasValue && !x.IsIntroPlaceholder).Select(x => x.Text).ToList();
        Assert.Equal(new[] { Persian, Family, "leaveher" }, lines);
    }

    [AvaloniaFact]
    public async Task ShareCard_KeepsTheJoinerInsideThePersianWord()
    {
        using var l = await LongLyricsWindowTests.LoadSidecar("[00:01.00]" + Persian + "\n[00:03.00]" + Family);
        var share = l.Vm.BuildShareViewModel(new AppSettings { ShareLyricsFollowPlayback = false })!;
        try
        {
            share.ClearSelectionCommand.Execute(null);
            share.ToggleLine(share.Lines[0]);
            var cardLine = Assert.Single(share.CardSpec.Lines);
            Assert.Equal(Persian, cardLine);
            // What the card draws (ShareCardRenderer's text funnel): the joiner stays in the word.
            Assert.Equal(Persian, ShareCardRenderer.SanitizeForRender(cardLine));
        }
        finally { share.Detach(); }
    }
}
