using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Noctis.Localization;
using Xunit;
using static Noctis.Tests.ListColumnsIssue151Tests;

namespace Noctis.Tests;

/// <summary>
/// Songs list header (12-18): the right-click column list follows a language switch. The page
/// is built once and kept (CachedViewLocator), and each column's name was read when it was
/// built, so after switching to Spanish the header said "Duración" while its menu still listed
/// "Time" (the row menu already rebuilds on a switch, ContextMenuV2ViewsTests).
/// </summary>
[Collection("Localization")] // switches Loc.Instance's language
public class SongsHeaderMenuLanguage1218Tests
{
    [AvaloniaFact]
    public void HeaderColumnMenu_AfterALanguageSwitch_ListsTheNewNames()
    {
        var (_, view, win) = MountSongs(3);
        try
        {
            Loc.Instance.SetCulture("es");
            var header = Header(view);
            var names = header.BuildMenu(view.Columns).Items.OfType<MenuItem>().Select(i => i.Header as string).ToList();
            Assert.Contains(Loc.T("LibrarySongs.Time"), names);
            Assert.Contains(Loc.T("LibrarySongs.Favorites"), names);
            Assert.Equal("Duración", Loc.T("LibrarySongs.Time"));
        }
        finally
        {
            Loc.Instance.SetCulture("en");
            win.Close();
        }
    }
}
