using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Noctis.Helpers;
using Noctis.Localization;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;
using UniformGrid = Avalonia.Controls.Primitives.UniformGrid;

namespace Noctis.Tests;

/// <summary>
/// Owner 12-17, Settings › Account &amp; Devices design A ("Tiles"): the account as one wide tile,
/// six equal tiles under it (Phone app, Guests, Other computer; Web Remote, Local API, This PC),
/// each opening its page in the same pop-up as Integrations; Connect a phone's code lives only
/// while its pop-up is open (as it did while its panel was open on the page); nothing secret on a
/// tile; the Settings search leads to the pop-ups' options.
/// </summary>
public class AccountTiles1217Tests
{
    /// <summary>By the view's name scope: a pop-up page never shown has no templates applied yet.</summary>
    private static T Named<T>(Control root, string name) where T : Control =>
        root.FindControl<T>(name) ?? root.GetVisualDescendants().OfType<T>().Single(c => c.Name == name);

    private static Point TopLeft(Visual v, Visual to) => v.TranslatePoint(default, to)!.Value;

    [AvaloniaFact]
    public async Task Tiles_StandInOrder_UnderTheAccountTile_ThreeAcross_SameHeight()
    {
        var (vm, root) = await AccountTiles1217ShotsTests.NewAccountSettings(signedIn: false);
        var (view, window) = IntegrationTiles1217Tests.Mount(vm);
        try
        {
            var grid = Named<UniformGrid>(view, "AccountTiles");
            var tiles = grid.Children.OfType<Border>().ToList();
            Assert.Equal(new[] { "PhoneTile", "GuestsTile", "ComputerTile", "WebRemoteTile", "LocalApiTile", "ThisPcTile" }, tiles.Select(t => t.Name));
            Assert.Equal(SettingsViewModel.AccountTileOrder,
                tiles.Select(t => (string)t.GetVisualDescendants().OfType<Button>().Single().CommandParameter!));
            Assert.Equal(3, grid.Columns);
            var p = tiles.Select(t => TopLeft(t, grid)).ToList();
            Assert.Equal(p[0].Y, p[2].Y, 0.5);
            Assert.Equal(p[3].Y, p[5].Y, 0.5);
            Assert.True(p[3].Y > p[0].Y);
            Assert.All(tiles, t => Assert.Equal(tiles[0].Bounds.Height, t.Bounds.Height, 0.5));
            // The account's wide tile is above them, as wide as the grid.
            var account = Named<Border>(view, "AccountTile");
            Assert.True(TopLeft(account, view).Y < TopLeft(grid, view).Y);
            Assert.Equal(grid.Bounds.Width, account.Bounds.Width, 1);

            // No field on the page but the name, edited where it stands (as before).
            var page = Named<StackPanel>(view, "AccountSyncTabPanel");
            Assert.All(page.GetVisualDescendants().OfType<TextBox>(), b => Assert.Contains("profile-name", b.Classes));
            // Signed out: Create account and the way to sign in with another computer.
            Assert.True(Named<Button>(view, "CreateAccountTileButton").IsEffectivelyVisible);
            Assert.True(Named<Button>(view, "SignInWithOtherComputerLink").IsEffectivelyVisible);

            var names = view.AccountParts().Select(x => AutomationProperties.GetName(x.Button)).ToList();
            Assert.Equal(names.Count, names.Distinct().Count());
            Assert.Equal("Connect Phone app", names[1]);
            Assert.Equal("Add Guests", names[2]);
            Assert.Equal("Turn on Web Remote", names[4]);
        }
        finally { window.Close(); await AccountTiles1217ShotsTests.Cleanup(vm, root); }
    }

    [AvaloniaFact]
    public async Task EachTile_OpensItsPopup_AndTheXClosesIt_FocusBackOnTheButton()
    {
        var (vm, root) = await AccountTiles1217ShotsTests.NewAccountSettings(signedIn: false);
        var (view, window) = IntegrationTiles1217Tests.Mount(vm);
        try
        {
            var layer = Named<Panel>(view, "IntegrationPopupLayer");
            foreach (var (key, _, page, button) in view.AccountParts().ToList())
            {
                button.Focus();
                button.Command!.Execute(button.CommandParameter);
                ArtistOverviewShotsTests.Pump(400);
                Assert.Equal(key, vm.OpenIntegration);
                Assert.True(page.IsEffectivelyVisible, key);
                Assert.All(view.PopupParts().Where(x => x.Key != key), x => Assert.False(x.Page.IsVisible));
                Named<Button>(view, "IntegrationPopupCloseButton").Command!.Execute(null);
                ArtistOverviewShotsTests.Pump(400);
                Assert.Null(vm.OpenIntegration);
                Assert.False(layer.IsVisible, key);
                Assert.Same(button, window.FocusManager!.GetFocusedElement());
            }
            // The forms take the focus in their first field.
            vm.OpenIntegrationPopupCommand.Execute(SettingsViewModel.AccountCreate);
            ArtistOverviewShotsTests.Pump(400);
            Assert.Same(Named<TextBox>(view, "CreateEmailBox"), window.FocusManager!.GetFocusedElement());
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            ArtistOverviewShotsTests.Pump(400);
            Assert.Null(vm.OpenIntegration);
            vm.OpenIntegrationPopupCommand.Execute(SettingsViewModel.AccountComputer);
            ArtistOverviewShotsTests.Pump(400);
            Assert.Same(Named<TextBox>(view, "ComputerLinkAddressBox"), window.FocusManager!.GetFocusedElement());
        }
        finally { window.Close(); await AccountTiles1217ShotsTests.Cleanup(vm, root); }
    }

    /// <summary>
    /// Connect a phone's one-time code lived while its panel was open: closing the panel, leaving
    /// the tab or Settings killed it (SettingsViewModel.Pairing). In the pop-up the same holds:
    /// closing it (X, Esc, Done, the dim, another tab, Settings closing) kills the code at once, so
    /// it never stays valid longer than it did. Other work goes on as it did when its part of the
    /// page was out of sight: the phone server and Web Remote keep running.
    /// </summary>
    [AvaloniaFact]
    public async Task ClosingThePhonePopup_KillsThePairingCode_AtOnce_TheServerRunsOn()
    {
        var (vm, root) = await AccountTiles1217ShotsTests.NewAccountSettings(signedIn: true);
        var (view, window) = IntegrationTiles1217Tests.Mount(vm);
        try
        {
            foreach (var close in new Action[]
                     {
                         () => Named<Button>(view, "IntegrationPopupCloseButton").Command!.Execute(null),
                         () => vm.CloseIntegrationPopupCommand.Execute(null),
                         () => vm.SelectedSettingsTab = SettingsViewModel.TabAbout,
                         () => vm.OnSettingsLeft(),
                     })
            {
                vm.SelectedSettingsTab = SettingsViewModel.TabAccountDevices;
                vm.OpenIntegrationPopupCommand.Execute(SettingsViewModel.AccountPhone);
                vm.TogglePairingCommand.Execute(null);
                ArtistOverviewShotsTests.Pump(300);
                Assert.True(vm.IsPairingVisible);
                Assert.True(vm.HasPairingQr, "no code was shown");
                Assert.Equal(Loc.T("Account.Tile.WaitingForPhone"), vm.PhoneTileStatus);
                Assert.True(Named<Image>(view, "PairingQrImage").IsEffectivelyVisible);

                close();
                Assert.False(vm.IsPairingVisible);
                Assert.False(vm.HasPairingQr);
                Assert.Equal(string.Empty, vm.PairingQrCountdown);
                Assert.True(vm.IsPhoneCardOpen, "the phone server stopped with the pop-up");
                Assert.Equal(Loc.Plural("Account.Tile.Phones", 1), vm.PhoneTileStatus);
            }
            // Reopened, it shows Connect a phone again, no code of its own.
            vm.SelectedSettingsTab = SettingsViewModel.TabAccountDevices;
            vm.OpenIntegrationPopupCommand.Execute(SettingsViewModel.AccountPhone);
            ArtistOverviewShotsTests.Pump(300);
            Assert.False(vm.HasPairingQr);
        }
        finally { window.Close(); await AccountTiles1217ShotsTests.Cleanup(vm, root); }
    }

    [AvaloniaFact]
    public async Task SignedIn_TilesSayWhatIsConnected_NoSecretOnATile()
    {
        var (vm, root) = await AccountTiles1217ShotsTests.NewAccountSettings(signedIn: true);
        var (view, window) = IntegrationTiles1217Tests.Mount(vm);
        try
        {
            Assert.True(vm.HasPrimaryAccount);
            Assert.Equal("1 phone", vm.PhoneTileStatus);
            Assert.Equal("Manage", vm.PhoneTileAction);
            Assert.Equal("1 guest", vm.GuestsTileStatus);
            Assert.Equal("Desk PC", vm.ThisPcTileStatus);
            Assert.True(Named<Border>(view, "AccountTile").GetVisualDescendants().OfType<Button>().Any(b => b.Name == "ManageAccountButton" && b.IsEffectivelyVisible));
            Assert.False(Named<Button>(view, "CreateAccountTileButton").IsEffectivelyVisible);

            // A new API key: shown masked in This PC's pop-up only; no tile or button name has it.
            vm.RegenerateServerApiKeyCommand.Execute(vm.PrimaryAccount);
            ArtistOverviewShotsTests.Pump(300);
            var key = vm.IssuedApiKey;
            Assert.False(string.IsNullOrEmpty(key));
            var page = Named<StackPanel>(view, "AccountSyncTabPanel");
            var shown = page.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text ?? "")
                .Concat(page.GetVisualDescendants().OfType<Control>().Select(c => AutomationProperties.GetName(c) ?? "")).ToList();
            Assert.DoesNotContain(shown, t => t.Contains(key, StringComparison.Ordinal));
            Assert.DoesNotContain(key, Named<SelectableTextBlock>(view, "ApiKeyText").Text ?? "");
            vm.ToggleIssuedApiKeyRevealCommand.Execute(null);
            Assert.Equal(key, Named<SelectableTextBlock>(view, "ApiKeyText").Text);
        }
        finally { window.Close(); await AccountTiles1217ShotsTests.Cleanup(vm, root); }
    }

    [AvaloniaFact]
    public async Task CreateAccount_ErrorsShowInThePopup_ThenTheTileShowsTheAccount()
    {
        var (vm, root) = await AccountTiles1217ShotsTests.NewAccountSettings(signedIn: false);
        var (view, window) = IntegrationTiles1217Tests.Mount(vm);
        try
        {
            Named<Button>(view, "CreateAccountTileButton").Command!.Execute(SettingsViewModel.AccountCreate);
            ArtistOverviewShotsTests.Pump(400);
            var popup = Named<Grid>(view, "AccountCreatePopup");
            Assert.True(popup.IsEffectivelyVisible);
            vm.NewServerUserName = "me@example.com";
            vm.NewServerUserPassword = "short";
            Named<Button>(view, "CreateAccountButton").Command!.Execute(null);
            ArtistOverviewShotsTests.Pump(400);
            Assert.False(vm.HasPrimaryAccount);
            Assert.Contains(popup.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == vm.ServerUserError && t.IsEffectivelyVisible && t.Text.Length > 0);

            vm.NewServerUserPassword = "correct horse";
            Named<Button>(view, "CreateAccountButton").Command!.Execute(null);
            ArtistOverviewShotsTests.Pump(500);
            Assert.True(vm.HasPrimaryAccount);
            Assert.Null(vm.OpenIntegration); // the pop-up closed; the tile shows the account
            Assert.Contains(Named<Border>(view, "AccountTile").GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "me@example.com" && t.IsEffectivelyVisible);
        }
        finally { window.Close(); await AccountTiles1217ShotsTests.Cleanup(vm, root); }
    }

    [AvaloniaFact]
    public async Task Guests_AddShowsTheFormAndItsButtonsInThePopup_AndTheTileCounts()
    {
        var (vm, root) = await AccountTiles1217ShotsTests.NewAccountSettings(signedIn: true);
        var (view, window) = IntegrationTiles1217Tests.Mount(vm);
        try
        {
            vm.OpenIntegrationPopupCommand.Execute(SettingsViewModel.AccountGuests);
            Named<Button>(view, "AddGuestButton").Command!.Execute(null);
            ArtistOverviewShotsTests.Pump(400);
            Assert.True(Named<TextBox>(view, "GuestNameBox").IsEffectivelyVisible);
            Assert.True(Named<Button>(view, "CreateGuestButton").IsEffectivelyVisible);
            vm.NewGuestName = "kim";
            vm.NewGuestPassword = "x";
            Named<Button>(view, "CreateGuestButton").Command!.Execute(null);
            ArtistOverviewShotsTests.Pump(300);
            Assert.True(Named<TextBlock>(view, "GuestErrorText").IsEffectivelyVisible);
            vm.NewGuestPassword = "guest pass 2";
            Named<Button>(view, "CreateGuestButton").Command!.Execute(null);
            ArtistOverviewShotsTests.Pump(300);
            Assert.Equal("2 guests", vm.GuestsTileStatus);
        }
        finally { window.Close(); await AccountTiles1217ShotsTests.Cleanup(vm, root); }
    }

    [AvaloniaFact]
    public async Task Search_FindsAPopupsOption_OnItsTile_AndEnterOpensIt()
    {
        var (vm, root) = await AccountTiles1217ShotsTests.NewAccountSettings(signedIn: false);
        var (view, window) = IntegrationTiles1217Tests.Mount(vm);
        try
        {
            var box = Named<TextBox>(view, "SettingsSearchBox");
            vm.SelectedSettingsTab = SettingsViewModel.TabGeneral;
            foreach (var (word, tile) in new[]
                     {
                         (Loc.T("Phone.PublicAddress"), "ThisPcTile"),
                         (Loc.T("Guests.Add"), "GuestsTile"),
                         (Loc.T("Settings.LocalApi"), "LocalApiTile"),
                         (Loc.T("Phone.Title"), "PhoneTile"),
                     })
            {
                box.Text = word;
                ArtistOverviewShotsTests.Pump(200);
                Assert.Equal(SettingsViewModel.TabAccountDevices, vm.SelectedSettingsTab);
                Assert.Contains(view.SearchIndexForTests!.Query(word), e => e.Card.Name == tile);
            }
            box.Text = Loc.T("Phone.PublicAddress");
            box.Focus();
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            ArtistOverviewShotsTests.Pump(400);
            Assert.Equal(SettingsViewModel.AccountThisPc, vm.OpenIntegration);
            Assert.True(Named<TextBox>(view, "PublicAddressBox").IsEffectivelyVisible);
        }
        finally { window.Close(); await AccountTiles1217ShotsTests.Cleanup(vm, root); }
    }

    [AvaloniaFact]
    public async Task AccountFeaturesOff_TheGatedTilesAreParked_AndDoNotOpen()
    {
        if (AccountFeatures.Enabled) return; // the parked look only shows with the feature flag off
        var (vm, root) = await AccountTiles1217ShotsTests.NewAccountSettings(signedIn: false);
        var (view, window) = IntegrationTiles1217Tests.Mount(vm);
        try
        {
            Assert.False(Named<Border>(view, "PhoneTile").IsEffectivelyEnabled);
            Assert.True(Named<Border>(view, "WebRemoteTile").IsEffectivelyEnabled);
        }
        finally { window.Close(); await AccountTiles1217ShotsTests.Cleanup(vm, root); }
    }
}
