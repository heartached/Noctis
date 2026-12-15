using Avalonia.Headless.XUnit;
using Noctis.Localization;
using Noctis.ViewModels;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// The top bar's page title is the localized form of the tab name (TabTitleKey). The Inbox page
/// had no entry there, so its title read "Inbox" in every language.
/// </summary>
[Collection("Localization")]
public class TopBarPageTitleTests
{
    [AvaloniaFact]
    public void InboxTitle_IsTranslated()
    {
        try
        {
            Loc.Instance.SetCulture("de");
            Assert.Equal("Eingang", Loc.T(TopBarViewModel.TabTitleKey("Inbox")));
        }
        finally { Loc.Instance.SetCulture("en"); }
    }
}
