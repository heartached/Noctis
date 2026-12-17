using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using UniformGrid = Avalonia.Controls.Primitives.UniformGrid;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Helpers;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;
using Noctis.Services.MediaServer;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 12-17, Settings › Integrations design C ("Tiles"): six equal tiles in the owner's order
/// (Discord, Last.fm, ListenBrainz; TIDAL, Scrobble settings, Music servers), one button each,
/// no field on the page; every button opens its service's pop-up over the sheet, which shows the
/// busy, error and connected states and closes on the X or Esc with the focus back on the
/// tile; TIDAL's tile leaves without a hole; the Settings search finds the pop-ups' options.
/// </summary>
public class IntegrationTiles1217Tests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "NoctisTests", "int1217-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        Loc.Instance.SetCulture("en");
        try { Directory.Delete(_root, true); } catch { }
    }

    internal sealed class NoPlays : IPlayHistoryService
    {
        public IReadOnlyList<PlayHistoryEvent> Events => Array.Empty<PlayHistoryEvent>();
        public Task PreloadAsync() => Task.CompletedTask;
        public void RecordPlay(Track track) { }
        public void RecordSkip(Track track) { }
        public Task FlushAsync() => Task.CompletedTask;
    }

    /// <summary>A ListenBrainz that accepts the token "good-token" (as "alice") and rejects any other.</summary>
    internal sealed class FakeListenBrainz : IListenBrainzService
    {
        private string? _token;
        public TaskCompletionSource? Gate;
        public bool IsAuthenticated => Username != null;
        public string? Username { get; private set; }
        public string ApiUrl { get; private set; } = ListenBrainzService.DefaultApiUrl;
        public ListenBrainzValidationError LastValidationError { get; private set; }
        public void Configure(string? userToken) => _token = userToken;
        public void SetApiUrl(string? apiUrl) => ApiUrl = ListenBrainzService.NormalizeApiUrl(apiUrl) ?? ListenBrainzService.DefaultApiUrl;
        public async Task<string?> ValidateTokenAsync(CancellationToken ct = default)
        {
            if (Gate is { } gate) await gate.Task;
            if (_token == "good-token") { LastValidationError = ListenBrainzValidationError.None; return Username = "alice"; }
            LastValidationError = ListenBrainzValidationError.InvalidToken;
            return Username = null;
        }
        public void Logout() { _token = null; Username = null; }
        public Task ScrobbleAsync(Track track, DateTime startedAt) => Task.CompletedTask;
        public Task UpdateNowPlayingAsync(Track track) => Task.CompletedTask;
    }

    /// <summary>A server that takes the password "sesame" and refuses any other.</summary>
    internal sealed class FakeServers : IMediaServerService
    {
        private IReadOnlyList<SourceConnection> _installed = Array.Empty<SourceConnection>();
        public SourceConnection? ActiveConnection => _installed.FirstOrDefault();
        public IReadOnlyList<SourceConnection> Connections => _installed;
        public bool IsConfigured => _installed.Count > 0;
        public event EventHandler? ActiveConnectionChanged { add { } remove { } }

        public Task<(MediaServerConnectResult result, SourceConnection connection)> ConnectAsync(
            SourceType type, string url, string username, string password, Guid? existingId, CancellationToken ct = default)
        {
            var connection = new SourceConnection
            {
                Id = existingId ?? Guid.NewGuid(), Name = "Subsonic", Type = type,
                BaseUriOrPath = url.Trim().TrimEnd('/'), Username = username, TokenOrPassword = password,
            };
            return Task.FromResult(password == "sesame"
                ? (MediaServerConnectResult.Ok(), connection)
                : (MediaServerConnectResult.Fail(MediaServerError.AuthFailed, Loc.T("Settings.Server.WrongLogin")), connection));
        }

        public void SetActiveConnection(SourceConnection? connection)
            => SetConnections(connection is null ? Array.Empty<SourceConnection>() : new[] { connection });
        public void SetConnections(IEnumerable<SourceConnection> connections) => _installed = connections.Where(c => c.Enabled).ToArray();
        public Task<IReadOnlyList<ServerAlbum>> GetAlbumsAsync(int offset, int limit, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<Track>> GetAlbumTracksAsync(ServerAlbum album, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ServerSearchResult> SearchAsync(string query, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<string?> EnsureAlbumArtworkAsync(ServerAlbum album, CancellationToken ct = default) => throw new NotSupportedException();
    }

    internal static async Task<SettingsViewModel> NewSettings(string root, AppSettings? seed = null, FakeListenBrainz? lb = null, FakeServers? servers = null)
    {
        var persistence = new PersistenceService(Path.Combine(root, Guid.NewGuid().ToString("N")));
        if (seed != null) await persistence.SaveSettingsAsync(seed);
        var vm = new SettingsViewModel(persistence, new FakeLibraryService(), new NoPlays(), servers ?? new FakeServers());
        vm.SetListenBrainz(lb ?? new FakeListenBrainz());
        await vm.LoadAsync();
        vm.SelectedSettingsTab = SettingsViewModel.TabIntegrations;
        return vm;
    }

    internal static (SettingsView View, Window Window) Mount(SettingsViewModel vm, double width = 1000, double height = 720)
    {
        ArtistOverviewShotsTests.EnsureAppStyles();
        AddToPlaylistDialogTests.EnsureAppStyles();
        var view = new SettingsView { DataContext = vm };
        var window = new Window { Width = width, Height = height, Content = view };
        window.Show();
        ArtistOverviewShotsTests.Pump(300);
        return (view, window);
    }

    private static T Named<T>(Control root, string name) where T : Control =>
        root.GetVisualDescendants().OfType<T>().Single(c => c.Name == name);

    private static Point TopLeft(Visual v, Visual to) => v.TranslatePoint(default, to)!.Value;

    [AvaloniaFact]
    public async Task Tiles_StandInTheOwnersOrder_ThreeAcross_SameHeight()
    {
        var vm = await NewSettings(_root);
        var (view, window) = Mount(vm);
        try
        {
            var grid = Named<UniformGrid>(view, "IntegrationTiles");
            var tiles = grid.Children.OfType<Border>().ToList();
            Assert.Equal(new[] { "DiscordTile", "LastFmTile", "ListenBrainzTile", "TidalTile", "ScrobbleTile", "ServersTile" },
                tiles.Select(t => t.Name));
            // Each tile's button opens its own service, in the view model's order.
            Assert.Equal(SettingsViewModel.IntegrationTileOrder,
                tiles.Select(t => (string)t.GetVisualDescendants().OfType<Button>().Single().CommandParameter!));
            Assert.Equal(3, grid.Columns);

            var p = tiles.Select(t => TopLeft(t, grid)).ToList();
            Assert.Equal(p[0].Y, p[1].Y, 0.5);
            Assert.Equal(p[1].Y, p[2].Y, 0.5);
            Assert.Equal(p[3].Y, p[4].Y, 0.5);
            Assert.Equal(p[4].Y, p[5].Y, 0.5);
            Assert.True(p[3].Y > p[0].Y);
            Assert.True(p[0].X < p[1].X && p[1].X < p[2].X);
            Assert.All(tiles, t => Assert.Equal(tiles[0].Bounds.Height, t.Bounds.Height, 0.5));
            Assert.All(tiles, t => Assert.Equal(tiles[0].Bounds.Width, t.Bounds.Width, 0.5));
            // The one button sits in the same spot on every tile.
            var buttons = tiles.Select(t => t.GetVisualDescendants().OfType<Button>().Single()).ToList();
            var b0 = TopLeft(buttons[0], tiles[0]).Y;
            Assert.All(buttons.Zip(tiles), bt => Assert.Equal(b0, TopLeft(bt.First, bt.Second).Y, 0.5));
            Assert.All(buttons, b => Assert.Equal(buttons[0].Bounds.Height, b.Bounds.Height, 0.5));

            // The centred line with Browse plugins under them.
            var more = Named<Border>(view, "MoreIntegrationsCard");
            Assert.True(TopLeft(more, grid).Y > p[5].Y);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void Columns_FollowTheWidth()
    {
        foreach (var (width, columns) in new[] { (900.0, 3), (608, 3), (560, 2), (394, 2), (300, 1) })
            Assert.Equal(columns, SettingsView.IntegrationColumnsFor(width));
    }

    [AvaloniaFact]
    public async Task Page_ShowsNoField_AndEveryButtonSaysItsService()
    {
        var vm = await NewSettings(_root);
        var (view, window) = Mount(vm);
        try
        {
            var page = Named<StackPanel>(view, "IntegrationsTabPanel");
            Assert.Empty(page.GetVisualDescendants().OfType<TextBox>());
            Assert.Empty(page.GetVisualDescendants().OfType<ComboBox>());
            Assert.Empty(page.GetVisualDescendants().OfType<Noctis.Controls.LottieToggle>());

            var names = view.IntegrationParts().Select(p => AutomationProperties.GetName(p.Button)).ToList();
            Assert.Equal(names.Count, names.Distinct().Count());
            Assert.Equal(Loc.T("Integrations.Tile.ButtonName", Loc.T("Settings.Connect"), "Last.fm"), names[1]);
            Assert.Equal("Connect Last.fm", names[1]);
            Assert.Equal("Turn on Discord", names[0]);
            Assert.Equal("Change Scrobble settings", names[4]);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task EachButton_OpensItsPopup_AndTheXClosesIt_FocusBackOnTheButton()
    {
        var vm = await NewSettings(_root);
        var (view, window) = Mount(vm);
        try
        {
            var layer = Named<Panel>(view, "IntegrationPopupLayer");
            foreach (var (key, _, page, button) in view.IntegrationParts().ToList())
            {
                button.Focus();
                button.Command!.Execute(button.CommandParameter);
                ArtistOverviewShotsTests.Pump(400);
                Assert.Equal(key, vm.OpenIntegration);
                Assert.Equal(key, view.ShownIntegrationForTests);
                Assert.True(layer.IsVisible);
                Assert.True(page.IsEffectivelyVisible, key);
                Assert.All(view.IntegrationParts().Where(p => p.Key != key), p => Assert.False(p.Page.IsVisible));
                var card = Named<Border>(view, "IntegrationPopupCard");
                Assert.True(card.Opacity > 0.99, key);
                // The focus went into the pop-up: a sign-in form's first field, else the card itself.
                var focused = window.FocusManager!.GetFocusedElement() as Visual;
                Assert.True(focused != null && (ReferenceEquals(focused, card) || card.IsVisualAncestorOf(focused)), key + ": focus " + focused);
                if (key == SettingsViewModel.IntegrationListenBrainz) Assert.Same(Named<TextBox>(view, "ListenBrainzTokenBox"), focused);
                if (key == SettingsViewModel.IntegrationServers) Assert.IsType<ComboBox>(focused); // Server type, the first field

                Named<Button>(view, "IntegrationPopupCloseButton").Command!.Execute(null);
                ArtistOverviewShotsTests.Pump(400);
                Assert.Null(vm.OpenIntegration);
                Assert.False(layer.IsVisible, key);
                Assert.Same(button, window.FocusManager!.GetFocusedElement());
            }
        }
        finally { window.Close(); }
    }

    /// <summary>A button that reads "Turn on" turns it on and shows its options; once on it only opens them.</summary>
    [AvaloniaFact]
    public async Task TurnOn_TurnsItOn_AndOpensItsOptions()
    {
        var vm = await NewSettings(_root);
        var (view, window) = Mount(vm);
        try
        {
            foreach (var (name, key, isOn) in new (string, string, Func<bool>)[]
                     {
                         ("DiscordTileButton", SettingsViewModel.IntegrationDiscord, () => vm.DiscordRichPresenceEnabled),
                         ("WebRemoteTileButton", SettingsViewModel.AccountWebRemote, () => vm.WebRemoteEnabled),
                         ("LocalApiTileButton", SettingsViewModel.AccountLocalApi, () => vm.LocalApiEnabled),
                     })
            {
                vm.SelectedSettingsTab = SettingsViewModel.TabOfPopup(key)!;
                ArtistOverviewShotsTests.Pump(300);
                var button = Named<Button>(view, name);
                Assert.False(isOn(), name);
                for (var press = 0; press < 2; press++)
                {
                    button.Command!.Execute(button.CommandParameter);
                    Assert.True(isOn(), name);
                    Assert.Equal(key, vm.OpenIntegration);
                    vm.OpenIntegration = null;
                }
            }
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task Esc_ClosesThePopup_AndAClickOnTheTileOpensIt()
    {
        var vm = await NewSettings(_root);
        var (view, window) = Mount(vm);
        try
        {
            // A click on the tile's empty part (above its name), not on its button.
            var tile = Named<Border>(view, "ListenBrainzTile");
            var at = tile.TranslatePoint(new Point(tile.Bounds.Width / 2, 12), window)!.Value;
            window.MouseDown(at, MouseButton.Left);
            window.MouseUp(at, MouseButton.Left);
            ArtistOverviewShotsTests.Pump(400);
            Assert.Equal(SettingsViewModel.IntegrationListenBrainz, vm.OpenIntegration);
            // The first field has the focus: Esc there closes the pop-up (not Settings).
            Assert.Same(Named<TextBox>(view, "ListenBrainzTokenBox"), window.FocusManager!.GetFocusedElement());
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            ArtistOverviewShotsTests.Pump(400);
            Assert.Null(vm.OpenIntegration);
            Assert.False(Named<Panel>(view, "IntegrationPopupLayer").IsVisible);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task ListenBrainz_ShowsItsErrorsInThePopup_ThenConnects_AndTheTileFollows()
    {
        var lb = new FakeListenBrainz();
        var vm = await NewSettings(_root, lb: lb);
        var (view, window) = Mount(vm);
        try
        {
            vm.OpenIntegrationPopupCommand.Execute(SettingsViewModel.IntegrationListenBrainz);
            ArtistOverviewShotsTests.Pump(300);
            var error = Named<TextBlock>(view, "ListenBrainzErrorText");
            var connect = Named<Button>(view, "ListenBrainzConnectButton");

            // Empty token.
            connect.Command!.Execute(null);
            ArtistOverviewShotsTests.Pump(400);
            Assert.Equal(Loc.T("Settings.TokenRequired"), error.Text);
            Assert.True(error.IsEffectivelyVisible);

            // The own-server field only once asked for; a bad address says so.
            Assert.False(Named<TextBox>(view, "ListenBrainzApiUrlBox").IsEffectivelyVisible);
            Named<Button>(view, "ListenBrainzOwnServerLink").Command!.Execute(null);
            ArtistOverviewShotsTests.Pump(300);
            Assert.True(Named<TextBox>(view, "ListenBrainzApiUrlBox").IsEffectivelyVisible);
            vm.ListenBrainzToken = "bad-token";
            vm.ListenBrainzApiUrl = "ftp://nope";
            connect.Command!.Execute(null);
            ArtistOverviewShotsTests.Pump(300);
            Assert.Equal(Loc.T("Settings.ListenBrainzUrlInvalid"), error.Text);
            vm.ListenBrainzApiUrl = "";

            // Rejected token: checking first (the button says so and the tile spins), then the error.
            lb.Gate = new TaskCompletionSource();
            var run = vm.TestListenBrainzCommand.ExecuteAsync(null);
            ArtistOverviewShotsTests.Pump(200);
            Assert.True(vm.IsListenBrainzChecking);
            Assert.False(connect.IsEffectivelyEnabled);
            Assert.Equal(Loc.T("Settings.Connecting"), vm.ListenBrainzTileStatus);
            lb.Gate.SetResult();
            await run;
            ArtistOverviewShotsTests.Pump(400);
            Assert.Equal(Loc.T("Settings.ListenBrainzTokenRejected"), error.Text);
            Assert.True(error.IsEffectivelyVisible);
            Assert.Equal(Loc.T("Settings.NotConnected"), vm.ListenBrainzTileStatus);

            // Good token: the pop-up turns to the options, the tile says who.
            lb.Gate = null;
            vm.ListenBrainzToken = "good-token";
            await vm.TestListenBrainzCommand.ExecuteAsync(null);
            ArtistOverviewShotsTests.Pump(500);
            Assert.True(vm.IsListenBrainzConnected);
            Assert.False(error.IsEffectivelyVisible);
            Assert.Equal("alice", vm.ListenBrainzTileStatus);
            Assert.Equal(Loc.T("Integrations.Tile.Manage"), vm.ListenBrainzTileAction);
            var tile = Named<Border>(view, "ListenBrainzTile");
            Assert.Contains(tile.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "alice" && t.IsEffectivelyVisible);
            Assert.Contains(tile.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Ellipse>(), e => e.Classes.Contains("tile-dot") && e.IsEffectivelyVisible);
            var popup = Named<Grid>(view, "ListenBrainzPopup");
            Assert.Contains(popup.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == Loc.T("Integrations.Popup.SignedInAs", "alice") && t.IsEffectivelyVisible);
            Assert.Contains(popup.GetVisualDescendants().OfType<Button>(), b => b.Content as string == Loc.T("Settings.Disconnect") && b.IsEffectivelyVisible);
            Assert.False(Named<TextBox>(view, "ListenBrainzTokenBox").IsEffectivelyVisible);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task MusicServer_WrongPassword_ShowsInThePopup_ThenConnects_AndTheTileCounts()
    {
        var vm = await NewSettings(_root, servers: new FakeServers());
        var (view, window) = Mount(vm);
        try
        {
            vm.OpenIntegrationPopupCommand.Execute(SettingsViewModel.IntegrationServers);
            ArtistOverviewShotsTests.Pump(300);
            var popup = Named<Grid>(view, "ServersPopup");
            Assert.True(Named<Grid>(view, "MediaServerForm").IsEffectivelyVisible);
            var error = Named<TextBlock>(view, "MediaServerErrorText");

            vm.MediaServerType = "Navidrome";
            vm.MediaServerUrl = "https://music.home.lan";
            vm.MediaServerUsername = "nightowl";
            vm.MediaServerPassword = "wrong";
            await vm.ConnectMediaServerCommand.ExecuteAsync(null);
            ArtistOverviewShotsTests.Pump(300);
            Assert.True(error.IsEffectivelyVisible);
            Assert.Equal(Loc.T("Settings.Server.WrongLogin"), error.Text);
            Assert.Equal(Loc.T("Settings.NotConnected"), vm.ServersTileStatus);

            vm.MediaServerPassword = "sesame";
            await vm.ConnectMediaServerCommand.ExecuteAsync(null);
            ArtistOverviewShotsTests.Pump(500);
            Assert.False(error.IsEffectivelyVisible);
            Assert.Equal("1 server", vm.ServersTileStatus);
            Assert.Equal("Manage", vm.ServersTileAction);
            Assert.True(Named<ItemsControl>(view, "MediaServerList").IsEffectivelyVisible);
            Assert.False(Named<Grid>(view, "MediaServerForm").IsEffectivelyVisible);
            // Add server shows the form under the list; Cancel goes back to the list, not out.
            Named<Button>(view, "AddMediaServerButton").Command!.Execute(null);
            ArtistOverviewShotsTests.Pump(400);
            Assert.True(Named<Grid>(view, "MediaServerForm").IsEffectivelyVisible);
            vm.CancelIntegrationFormCommand.Execute(null);
            ArtistOverviewShotsTests.Pump(400);
            Assert.Equal(SettingsViewModel.IntegrationServers, vm.OpenIntegration);
            Assert.False(Named<Grid>(view, "MediaServerForm").IsEffectivelyVisible);
            Assert.True(popup.IsEffectivelyVisible);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task LastFm_WaitingForTheBrowser_ShowsInThePopup_AndCancelStopsIt()
    {
        var vm = await NewSettings(_root);
        var (view, window) = Mount(vm);
        try
        {
            vm.OpenIntegrationPopupCommand.Execute(SettingsViewModel.IntegrationLastFm);
            ArtistOverviewShotsTests.Pump(300);
            var popup = Named<Grid>(view, "LastFmPopup");
            bool Shows(string text) => popup.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == text && t.IsEffectivelyVisible);
            Assert.True(Shows(Loc.T("Integrations.Popup.LastFmLead")));

            vm.IsLastFmAuthWaiting = true; // LoginLastFm opened the browser (a test must not)
            ArtistOverviewShotsTests.Pump(300);
            Assert.True(Shows(Loc.T("Integrations.Popup.LastFmWaiting")));
            Assert.Equal(Loc.T("Settings.Connecting"), vm.LastFmTileStatus);
            // Connect waits (it says so), Cancel stops the sign-in and the pop-up stays.
            var connect = Named<Button>(view, "LastFmConnectButton");
            Assert.False(connect.IsEffectivelyEnabled);
            Assert.Contains(connect.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == Loc.T("Settings.Connecting") && t.IsEffectivelyVisible);
            var cancel = popup.GetVisualDescendants().OfType<Button>().Single(b => b.IsEffectivelyVisible && b.Command == vm.CancelIntegrationFormCommand);
            cancel.Command!.Execute(null);
            ArtistOverviewShotsTests.Pump(300);
            Assert.False(vm.IsLastFmAuthWaiting);
            Assert.True(Shows(Loc.T("Integrations.Popup.LastFmLead")));
            Assert.Equal(SettingsViewModel.IntegrationLastFm, vm.OpenIntegration);

            // Signed in (a session from another start): the options, Disconnect and Done.
            vm.LastFmUsername = "nightowl";
            vm.IsLastFmConnected = true;
            ArtistOverviewShotsTests.Pump(500);
            Assert.True(Shows(Loc.T("Settings.LastFmTaste.Title")));
            Assert.True(Shows(Loc.T("Integrations.Popup.SignedInAs", "nightowl")));
            Assert.Equal("nightowl", vm.LastFmTileStatus);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task Tidal_Unavailable_LeavesNoHole()
    {
        var vm = await NewSettings(_root);
        vm.IsTidalAvailable = false;
        var (view, window) = Mount(vm);
        try
        {
            var grid = Named<UniformGrid>(view, "IntegrationTiles");
            Assert.False(Named<Border>(view, "TidalTile").IsVisible);
            Point At(string name) => TopLeft(Named<Border>(view, name), grid);
            // Scrobble settings and Music servers move up into TIDAL's place: row 2 starts with them.
            Assert.Equal(At("DiscordTile").X, At("ScrobbleTile").X, 0.5);
            Assert.True(At("ScrobbleTile").Y > At("DiscordTile").Y);
            Assert.Equal(At("LastFmTile").X, At("ServersTile").X, 0.5);
            vm.OpenIntegrationPopupCommand.Execute(SettingsViewModel.IntegrationTidal);
            Assert.Null(vm.OpenIntegration);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task Search_FindsAPopupsOption_OnItsTile_AndEnterOpensThatPopup()
    {
        var vm = await NewSettings(_root);
        Assert.False(vm.DiscordRichPresenceEnabled);
        var (view, window) = Mount(vm);
        try
        {
            var box = Named<TextBox>(view, "SettingsSearchBox");
            vm.SelectedSettingsTab = SettingsViewModel.TabGeneral;
            box.Text = Loc.T("Settings.DiscordShowWhenPaused");
            ArtistOverviewShotsTests.Pump(300);
            Assert.Equal(SettingsViewModel.TabIntegrations, vm.SelectedSettingsTab);
            Assert.Equal(1, vm.Sections.Single(s => s.Key == SettingsViewModel.TabIntegrations).MatchCount);
            var hit = Assert.Single(view.SearchIndexForTests!.Query(box.Text!));
            Assert.Equal("DiscordTile", hit.Card.Name);
            Assert.True(Named<Border>(view, "DiscordTile").IsVisible);
            Assert.False(Named<Border>(view, "LastFmTile").IsVisible); // search-hidden

            box.Focus();
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            ArtistOverviewShotsTests.Pump(400);
            Assert.Equal(SettingsViewModel.IntegrationDiscord, vm.OpenIntegration);
            Assert.True(Named<Grid>(view, "DiscordPopup").IsEffectivelyVisible);

            // Options of a service that is not signed in still find their tile (Last.fm and ListenBrainz).
            vm.CloseIntegrationPopupCommand.Execute(null);
            box.Text = Loc.T("Settings.PlayCountImport.Sync.Title");
            ArtistOverviewShotsTests.Pump(300);
            Assert.Equal(new[] { "LastFmTile", "ListenBrainzTile" },
                view.SearchIndexForTests!.Query(box.Text!).Select(e => e.Card.Name).OrderBy(n => n));
            // Scrobble settings' and Music servers' own rows.
            Assert.Equal("ScrobbleTile", Assert.Single(view.SearchIndexForTests!.Query(Loc.T("Settings.NotScrobbled"))).Card.Name);
            Assert.Contains(view.SearchIndexForTests!.Query(Loc.T("Settings.SERVERADDRESS")), e => e.Card.Name == "ServersTile");
            // Plugins: the line under the tiles.
            Assert.Contains(view.SearchIndexForTests!.Query(Loc.T("Integrations.More.Browse")), e => e.Card.Name == "MoreIntegrationsCard");
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task LeavingTheTab_ClosesThePopup()
    {
        var vm = await NewSettings(_root);
        var (view, window) = Mount(vm);
        try
        {
            vm.OpenIntegrationPopupCommand.Execute(SettingsViewModel.IntegrationScrobble);
            ArtistOverviewShotsTests.Pump(300);
            vm.SelectedSettingsTab = SettingsViewModel.TabAbout;
            ArtistOverviewShotsTests.Pump(400);
            Assert.Null(vm.OpenIntegration);
            Assert.False(Named<Panel>(view, "IntegrationPopupLayer").IsVisible);
            vm.SelectedSettingsTab = SettingsViewModel.TabIntegrations;
            vm.OpenIntegrationPopupCommand.Execute(SettingsViewModel.IntegrationScrobble);
            vm.OnSettingsLeft();
            Assert.Null(vm.OpenIntegration);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task SmallestWindow_ThePopupFits_AndItsMiddleScrolls()
    {
        // The Settings card at the 780 x 500 minimum window (MainWindow: card margin 24).
        var vm = await NewSettings(_root);
        vm.DiscordRichPresenceEnabled = true;
        var (view, window) = Mount(vm, 732, 452);
        try
        {
            vm.OpenIntegrationPopupCommand.Execute(SettingsViewModel.IntegrationDiscord);
            ArtistOverviewShotsTests.Pump(600);
            var card = Named<Border>(view, "IntegrationPopupCard");
            var layer = Named<Panel>(view, "IntegrationPopupLayer");
            var top = TopLeft(card, layer);
            Assert.True(top.Y >= 0 && top.Y + card.Bounds.Height <= layer.Bounds.Height + 0.5, $"card {top} {card.Bounds} in {layer.Bounds}");
            Assert.True(top.X >= 0 && top.X + card.Bounds.Width <= layer.Bounds.Width + 0.5);
            var scroller = Named<Grid>(view, "DiscordPopup").GetVisualDescendants().OfType<ScrollViewer>().First();
            Assert.True(scroller.Extent.Height > scroller.Viewport.Height, "the options scroll inside the card");
            // No footer (owner 12-17 evening: the X is its one close button): the card ends a short gap under the scroller.
            Assert.DoesNotContain(Named<Grid>(view, "DiscordPopup").GetVisualDescendants().OfType<Button>(), b => b.Classes.Contains("accent-btn"));
            var gap = card.Bounds.Height - (TopLeft(scroller, card).Y + scroller.Bounds.Height);
            Assert.InRange(gap, 9, 13);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task LongTranslations_KeepTheRowsEven()
    {
        foreach (var culture in new[] { "de", "ru", "fr" })
        {
            // The language comes from the settings (LoadAsync sets it).
            var vm = await NewSettings(_root, new AppSettings { Language = culture });
            Assert.Equal(culture, Loc.Instance.Culture.TwoLetterISOLanguageName);
            var (view, window) = Mount(vm, 820);
            try
            {
                var tiles = Named<UniformGrid>(view, "IntegrationTiles").Children.OfType<Border>().ToList();
                Assert.All(tiles, t => Assert.Equal(tiles[0].Bounds.Height, t.Bounds.Height, 0.5));
                foreach (var t in tiles)
                {
                    var button = t.GetVisualDescendants().OfType<Button>().Single();
                    Assert.True(button.Bounds.Width <= t.Bounds.Width - 16, $"{culture} {t.Name}");
                    foreach (var text in t.GetVisualDescendants().OfType<TextBlock>().Where(x => x.IsEffectivelyVisible))
                        Assert.True(TopLeft(text, t).X >= 0 && TopLeft(text, t).X + text.Bounds.Width <= t.Bounds.Width + 0.5, $"{culture} {t.Name} '{text.Text}'");
                }
            }
            finally { window.Close(); }
        }
    }
}
