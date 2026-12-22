using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using Noctis.Localization;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 12-17 evening: the Settings pop-ups (Account &amp; Devices and Integrations) had a round X
/// at the top right AND a red Done at the bottom right doing the same thing. Now: a page of options
/// (changes apply at once) closes by its X only and has no footer; a form has exactly one named
/// action at the bottom right plus the X; a Cancel shows only while it does something the X does
/// not (stops a browser sign-in, goes back to the server list, folds the guest form, drops the
/// code being compared).
/// </summary>
public class PopupCloseButtons1217eTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "NoctisTests", "pop1217e-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        Loc.Instance.SetCulture("en");
        try { Directory.Delete(_root, true); } catch { }
    }

    private static T Named<T>(Control root, string name) where T : Control =>
        root.FindControl<T>(name) ?? root.GetVisualDescendants().OfType<T>().Single(c => c.Name == name);

    private static Point TopLeft(Visual v, Visual to) => v.TranslatePoint(default, to)!.Value;

    /// <summary>The box of <paramref name="v"/> in <paramref name="to"/>'s coordinates, mirrored layouts included.</summary>
    private static Rect In(Visual v, Visual to) => new Rect(v.Bounds.Size).TransformToAABB(v.TransformToVisual(to)!.Value);

    private static string Label(Button b) =>
        b.Content as string
        ?? string.Join("|", b.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text));

    /// <summary>The visible buttons of the page's footer, in order (none when it has no footer).</summary>
    private static List<Button> Footer(Grid page) =>
        page.Children.Where(c => c.Classes.Contains("int-popup-foot") && c.IsVisible)
            .SelectMany(c => c.GetVisualDescendants().OfType<Button>())
            .Where(b => b.IsEffectivelyVisible).ToList();

    private static Grid PageOf(SettingsView view, string key) => view.PopupParts().Single(p => p.Key == key).Page;

    /// <summary>The rule, for the page shown now: one close button (the X); no Done; footer as expected;
    /// a footer-less page ends a short gap under its body; any Cancel keeps the pop-up open.</summary>
    private static void AssertCloseRule(SettingsView view, SettingsViewModel vm, string key, params string[] footer)
    {
        ArtistOverviewShotsTests.Pump(400);
        var page = PageOf(view, key);
        Assert.True(page.IsEffectivelyVisible, key);
        var x = Named<Button>(view, "IntegrationPopupCloseButton");
        Assert.True(x.IsEffectivelyVisible, key);

        var buttons = page.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible).ToList();
        Assert.DoesNotContain(buttons, b => ReferenceEquals(b.Command, vm.CloseIntegrationPopupCommand));
        // No Done in the footer (Connect a phone's own Done in the body ends the pairing, not the pop-up).
        Assert.DoesNotContain(Footer(page), b => Label(b) == Loc.T("Common.Done"));
        // Never two round buttons at the top: the X is the only icon-chip in the card's top band.
        var card = Named<Border>(view, "IntegrationPopupCard");
        Assert.DoesNotContain(buttons, b => b.Classes.Contains("icon-chip") && TopLeft(b, card).Y < 80);

        var foot = Footer(page);
        Assert.Equal(footer, foot.Select(Label).ToArray());
        Assert.True(foot.Count(b => b.Classes.Contains("accent-btn")) <= 1, key);

        if (foot.Count == 0)
        {
            Assert.Contains("no-foot", page.Classes);
            Assert.DoesNotContain(page.Children, c => c.Classes.Contains("int-popup-foot") && c.IsVisible);
            var body = page.Children.OfType<ScrollViewer>().Single();
            var gap = card.Bounds.Height - (TopLeft(body, card).Y + body.Bounds.Height);
            Assert.InRange(gap, 9, 13);
        }
        else Assert.DoesNotContain("no-foot", page.Classes);

        // A Cancel beside the action is never a second X: pressing it keeps the pop-up open.
        if (foot.FirstOrDefault(b => Label(b) == Loc.T("Settings.Cancel")) is { } cancel)
        {
            cancel.Command!.Execute(cancel.CommandParameter);
            ArtistOverviewShotsTests.Pump(200);
            Assert.Equal(key, vm.OpenIntegration);
        }
    }

    private static void Open(SettingsViewModel vm, string key)
    {
        vm.OpenIntegrationPopupCommand.Execute(key);
        ArtistOverviewShotsTests.Pump(300);
        Assert.Equal(key, vm.OpenIntegration);
    }

    [AvaloniaFact]
    public async Task Integrations_EachPopupHasOneCloseButton_AndOneActionAtMost()
    {
        var vm = await IntegrationTiles1217Tests.NewSettings(_root, lb: new IntegrationTiles1217Tests.FakeListenBrainz());
        vm.IsTidalAvailable = true;
        var (view, window) = IntegrationTiles1217Tests.Mount(vm);
        try
        {
            string connect = Loc.T("Settings.Connect"), cancel = Loc.T("Settings.Cancel"), disconnect = Loc.T("Settings.Disconnect");

            // Options only: no footer.
            Open(vm, SettingsViewModel.IntegrationDiscord);
            AssertCloseRule(view, vm, SettingsViewModel.IntegrationDiscord);
            vm.DiscordRichPresenceEnabled = true;
            AssertCloseRule(view, vm, SettingsViewModel.IntegrationDiscord);
            Open(vm, SettingsViewModel.IntegrationScrobble);
            AssertCloseRule(view, vm, SettingsViewModel.IntegrationScrobble);

            // Last.fm: Connect; while the browser waits, Cancel (stops it) beside Connecting; signed in, Disconnect.
            Open(vm, SettingsViewModel.IntegrationLastFm);
            AssertCloseRule(view, vm, SettingsViewModel.IntegrationLastFm, connect);
            vm.IsLastFmAuthWaiting = true;
            AssertCloseRule(view, vm, SettingsViewModel.IntegrationLastFm, cancel, Loc.T("Settings.Connecting"));
            Assert.False(vm.IsLastFmAuthWaiting); // the Cancel stopped the sign-in
            vm.LastFmUsername = "nightowl";
            vm.IsLastFmConnected = true;
            AssertCloseRule(view, vm, SettingsViewModel.IntegrationLastFm, disconnect);

            // ListenBrainz: Connect alone (its Cancel only closed); signed in, Disconnect.
            Open(vm, SettingsViewModel.IntegrationListenBrainz);
            AssertCloseRule(view, vm, SettingsViewModel.IntegrationListenBrainz, connect);
            vm.ListenBrainzToken = "good-token";
            await vm.TestListenBrainzCommand.ExecuteAsync(null);
            AssertCloseRule(view, vm, SettingsViewModel.IntegrationListenBrainz, disconnect);

            // TIDAL: as Last.fm.
            Open(vm, SettingsViewModel.IntegrationTidal);
            AssertCloseRule(view, vm, SettingsViewModel.IntegrationTidal, connect);
            vm.IsTidalBusy = true;
            ArtistOverviewShotsTests.Pump(200);
            Assert.Equal(new[] { cancel, Loc.T("Settings.Connecting") }, Footer(PageOf(view, SettingsViewModel.IntegrationTidal)).Select(Label));
            vm.IsTidalBusy = false;
            vm.IsTidalConnected = true;
            AssertCloseRule(view, vm, SettingsViewModel.IntegrationTidal, disconnect);

            // Music servers: the form's Connect; the list has no footer; Add server: Cancel (back to the list) + Connect.
            Open(vm, SettingsViewModel.IntegrationServers);
            AssertCloseRule(view, vm, SettingsViewModel.IntegrationServers, connect);
            vm.MediaServerType = "Navidrome";
            vm.MediaServerUrl = "https://music.home.lan";
            vm.MediaServerUsername = "nightowl";
            vm.MediaServerPassword = "sesame";
            await vm.ConnectMediaServerCommand.ExecuteAsync(null);
            AssertCloseRule(view, vm, SettingsViewModel.IntegrationServers);
            vm.AddMediaServerCommand.Execute(null);
            AssertCloseRule(view, vm, SettingsViewModel.IntegrationServers, cancel, connect);
            Assert.False(vm.IsAddingMediaServer); // Cancel went back to the list
            AssertCloseRule(view, vm, SettingsViewModel.IntegrationServers);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task AccountDevices_EachPopupHasOneCloseButton_AndOneActionAtMost()
    {
        var (vm, root) = await AccountTiles1217ShotsTests.NewAccountSettings(signedIn: true);
        var (view, window) = IntegrationTiles1217Tests.Mount(vm);
        try
        {
            string cancel = Loc.T("Settings.Cancel");
            foreach (var key in new[] { SettingsViewModel.AccountPhone, SettingsViewModel.AccountWebRemote, SettingsViewModel.AccountLocalApi, SettingsViewModel.AccountThisPc })
            {
                Open(vm, key);
                AssertCloseRule(view, vm, key);
            }
            // Connect a phone shows the code: still options only (its own button ends the pairing).
            Open(vm, SettingsViewModel.AccountPhone);
            vm.TogglePairingCommand.Execute(null);
            AssertCloseRule(view, vm, SettingsViewModel.AccountPhone);

            // Guests: the list has no footer; Add guest: Cancel (folds the form) + Create.
            Open(vm, SettingsViewModel.AccountGuests);
            AssertCloseRule(view, vm, SettingsViewModel.AccountGuests);
            vm.ToggleAddGuestCommand.Execute(null);
            AssertCloseRule(view, vm, SettingsViewModel.AccountGuests, cancel, Loc.T("AccountSync.Create"));
            Assert.False(vm.IsAddGuestVisible);
            AssertCloseRule(view, vm, SettingsViewModel.AccountGuests);

            // Other computer: Connect alone; comparing the code: Cancel (drops it) + Sign in; signed in: no footer.
            Open(vm, SettingsViewModel.AccountComputer);
            AssertCloseRule(view, vm, SettingsViewModel.AccountComputer, Loc.T("PcSync.Connect"));
            vm.IsComputerLinkConfirming = true;
            AssertCloseRule(view, vm, SettingsViewModel.AccountComputer, cancel, Loc.T("PcSync.SignIn"));
            Assert.False(vm.IsComputerLinkConfirming);
            vm.IsComputerLinked = true;
            AssertCloseRule(view, vm, SettingsViewModel.AccountComputer);
            vm.IsComputerLinked = false;
        }
        finally { window.Close(); await AccountTiles1217ShotsTests.Cleanup(vm, root); }
    }

    [AvaloniaFact]
    public async Task CreateAccount_HasCreateAlone()
    {
        var (vm, root) = await AccountTiles1217ShotsTests.NewAccountSettings(signedIn: false);
        var (view, window) = IntegrationTiles1217Tests.Mount(vm);
        try
        {
            Open(vm, SettingsViewModel.AccountCreate);
            AssertCloseRule(view, vm, SettingsViewModel.AccountCreate, Loc.T("AccountSync.Create"));
            // Enter in the password box still runs Create (the one action).
            Assert.Contains(Named<TextBox>(view, "CreatePasswordBox").KeyBindings, k => ReferenceEquals(k.Command, vm.CreatePrimaryAccountCommand));
        }
        finally { window.Close(); await AccountTiles1217ShotsTests.Cleanup(vm, root); }
    }

    /// <summary>Done only ran CloseIntegrationPopup: This PC's two fields apply as they are typed,
    /// so closing by Esc (or the X, or the dim) keeps them.</summary>
    [AvaloniaFact]
    public async Task ThisPc_TypedValues_StayAfterClosingWithoutDone()
    {
        var dir = Path.Combine(_root, "thispc");
        var vm = new SettingsViewModel(new Noctis.Services.PersistenceService(dir), new FakeLibraryService(),
            new IntegrationTiles1217Tests.NoPlays(), new IntegrationTiles1217Tests.FakeServers());
        await vm.LoadAsync();
        vm.SelectedSettingsTab = SettingsViewModel.TabAccountDevices;
        var (view, window) = IntegrationTiles1217Tests.Mount(vm);
        try
        {
            Open(vm, SettingsViewModel.AccountThisPc);
            var page = PageOf(view, SettingsViewModel.AccountThisPc);
            var nameBox = page.GetVisualDescendants().OfType<TextBox>().First(b => b.Name != "PublicAddressBox");
            nameBox.Focus();
            nameBox.Text = "";
            window.KeyTextInput("Den PC");
            var address = Named<TextBox>(view, "PublicAddressBox");
            address.Focus();
            window.KeyTextInput("music.example.com");
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            ArtistOverviewShotsTests.Pump(400);
            Assert.Null(vm.OpenIntegration);
            Assert.Equal("Den PC", vm.SyncDeviceName);
            Assert.Equal("https://music.example.com", vm.NoctisServerPublicUrl);

            // On disk too.
            await vm.SaveAsync();
            var saved = await new Noctis.Services.PersistenceService(dir).LoadSettingsAsync();
            Assert.Equal("Den PC", saved.SyncDeviceName);
            Assert.Equal("https://music.example.com", saved.NoctisServerPublicUrl);
        }
        finally { window.Close(); }
    }

    /// <summary>A form's one action by Enter, and the focus after it: when the button or field that
    /// had it folds away, the card takes it, so Tab and Esc still work.</summary>
    [AvaloniaFact]
    public async Task Guests_EnterCreates_AndTheFocusStaysInTheCard_EscThenCloses()
    {
        var (vm, root) = await AccountTiles1217ShotsTests.NewAccountSettings(signedIn: true);
        var (view, window) = IntegrationTiles1217Tests.Mount(vm);
        try
        {
            Open(vm, SettingsViewModel.AccountGuests);
            vm.ToggleAddGuestCommand.Execute(null);
            ArtistOverviewShotsTests.Pump(400);
            vm.NewGuestName = "kim";
            vm.NewGuestPassword = "guest pass 2";
            var box = Named<TextBox>(view, "GuestPasswordBox");
            box.Focus();
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            ArtistOverviewShotsTests.Pump(500);
            Assert.False(vm.IsAddGuestVisible);
            Assert.Equal("2 guests", vm.GuestsTileStatus);
            var card = Named<Border>(view, "IntegrationPopupCard");
            var focused = window.FocusManager!.GetFocusedElement() as Visual;
            Assert.True(focused is not null && (ReferenceEquals(focused, card) || card.IsVisualAncestorOf(focused)) && ((InputElement)focused).IsEffectivelyVisible,
                "focus " + focused);
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            ArtistOverviewShotsTests.Pump(400);
            Assert.Null(vm.OpenIntegration);
        }
        finally { window.Close(); await AccountTiles1217ShotsTests.Cleanup(vm, root); }
    }

    /// <summary>Right to left: the X and the footer mirror, and a page with no footer still ends
    /// under its last row.</summary>
    [AvaloniaFact]
    public async Task RightToLeft_XAndFooterMirror()
    {
        var vm = await IntegrationTiles1217Tests.NewSettings(_root, new Noctis.Models.AppSettings { Language = "ar" });
        var (view, window) = IntegrationTiles1217Tests.Mount(vm);
        view.FlowDirection = FlowDirection.RightToLeft;
        ArtistOverviewShotsTests.Pump(200);
        try
        {
            var card = Named<Border>(view, "IntegrationPopupCard");
            var x = Named<Button>(view, "IntegrationPopupCloseButton");
            Open(vm, SettingsViewModel.IntegrationScrobble);
            AssertCloseRule(view, vm, SettingsViewModel.IntegrationScrobble);
            // Mirrored: the X is in the card's left half.
            Assert.True(In(x, window).Center.X < In(card, window).Center.X, $"X at {In(x, window)} card {In(card, window)}");

            Open(vm, SettingsViewModel.IntegrationListenBrainz);
            AssertCloseRule(view, vm, SettingsViewModel.IntegrationListenBrainz, Loc.T("Settings.Connect"));
            var connect = Named<Button>(view, "ListenBrainzConnectButton");
            var box = In(connect, window);
            var cardBox = In(card, window);
            Assert.True(box.Center.X < cardBox.Center.X, $"Connect sits at the bottom left in right-to-left ({box} in {cardBox})");
            Assert.True(box.X > cardBox.X);
        }
        finally { window.Close(); }
    }
}
