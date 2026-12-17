using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media.Transformation;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.Helpers;
using Noctis.ViewModels;

namespace Noctis.Views;

/// <summary>
/// Settings › Integrations, design C (owner 12-17): the tiles' columns, a click anywhere on a tile,
/// and the pop-up over the sheet (SettingsViewModel.OpenIntegration). The pop-up moves with the
/// pill pop-ups' motion (PillDialogHost.PrepareInnerCard / AnimateInnerCard); focus goes to its
/// first field on open and back to the tile's button on close.
/// </summary>
public partial class SettingsView
{
    /// <summary>Narrowest a tile gets before the grid drops a column, and the gap between tiles
    /// (the UniformGrid's spacing in SettingsView.axaml).</summary>
    internal const double IntegrationTileMinWidth = 190;
    internal const double IntegrationTileGap = 14;
    internal const int IntegrationMaxColumns = 3;

    /// <summary>Tiles per row for a page <paramref name="width"/> wide: three at the normal Settings
    /// width, fewer when narrow, at least one.</summary>
    internal static int IntegrationColumnsFor(double width)
        => Math.Clamp((int)Math.Floor((width + IntegrationTileGap) / (IntegrationTileMinWidth + IntegrationTileGap)), 1, IntegrationMaxColumns);

    /// <summary>Each service: its key, its tile, its page in the pop-up and the tile's button.</summary>
    internal IEnumerable<(string Key, Border Tile, Grid Page, Button Button)> IntegrationParts()
    {
        yield return (SettingsViewModel.IntegrationDiscord, DiscordTile, DiscordPopup, DiscordTileButton);
        yield return (SettingsViewModel.IntegrationLastFm, LastFmTile, LastFmPopup, LastFmTileButton);
        yield return (SettingsViewModel.IntegrationListenBrainz, ListenBrainzTile, ListenBrainzPopup, ListenBrainzTileButton);
        yield return (SettingsViewModel.IntegrationTidal, TidalTile, TidalPopup, TidalTileButton);
        yield return (SettingsViewModel.IntegrationScrobble, ScrobbleTile, ScrobblePopup, ScrobbleTileButton);
        yield return (SettingsViewModel.IntegrationServers, ServersTile, ServersPopup, ServersTileButton);
    }

    /// <summary>Account &amp; Devices design A (owner 12-17): the same tiles and pop-up for the account
    /// (its wide tile opens Create your account) and the six device tiles.</summary>
    internal IEnumerable<(string Key, Border Tile, Grid Page, Button Button)> AccountParts()
    {
        yield return (SettingsViewModel.AccountCreate, AccountTile, AccountCreatePopup, CreateAccountTileButton);
        yield return (SettingsViewModel.AccountPhone, PhoneTile, PhonePopup, PhoneTileButton);
        yield return (SettingsViewModel.AccountGuests, GuestsTile, GuestsPopup, GuestsTileButton);
        yield return (SettingsViewModel.AccountComputer, ComputerTile, ComputerPopup, ComputerTileButton);
        yield return (SettingsViewModel.AccountWebRemote, WebRemoteTile, WebRemotePopup, WebRemoteTileButton);
        yield return (SettingsViewModel.AccountLocalApi, LocalApiTile, LocalApiPopup, LocalApiTileButton);
        yield return (SettingsViewModel.AccountThisPc, ThisPcTile, ThisPcPopup, ThisPcTileButton);
    }

    /// <summary>Every page of the shared pop-up, with its tile and the tile's button.</summary>
    internal IEnumerable<(string Key, Border Tile, Grid Page, Button Button)> PopupParts() => IntegrationParts().Concat(AccountParts());

    /// <summary>The pop-up a tile stands for (a search hit), or null for any other card.</summary>
    internal string? IntegrationKeyOf(Border card)
        => PopupParts().Where(p => ReferenceEquals(p.Tile, card)).Select(p => p.Key).FirstOrDefault();

    // The page in the card: it stays while the close plays, so the card never fades out empty.
    private string? _shownIntegration;
    // The tile whose button takes the focus back when the pop-up closes.
    private string? _integrationOpener;
    private int _integrationGeneration;
    private bool _integrationCardPrepared;

    /// <summary>The page the pop-up shows (tests), null while it is shut.</summary>
    internal string? ShownIntegrationForTests => IntegrationPopupLayer.IsVisible ? _shownIntegration : null;

    private void InitIntegrations()
    {
        IntegrationTiles.SizeChanged += (_, e) => LayoutIntegrationTiles(IntegrationTiles, e.NewSize.Width);
        AccountTiles.SizeChanged += (_, e) => LayoutIntegrationTiles(AccountTiles, e.NewSize.Width);
        foreach (var (key, tile, page, _) in PopupParts())
        {
            // A search for an option in a pop-up finds its tile.
            SettingsSearchIndex.SetSearchBody(tile, page);
            // The account's wide tile holds its own controls (picture, name): only its button opens.
            if (ReferenceEquals(tile, AccountTile)) continue;
            // Anywhere on the tile opens it, as its button does (the button handles its own click).
            tile.Tapped += (_, e) =>
            {
                if (!tile.IsEffectivelyEnabled) return;
                if ((e.Source as Visual)?.FindAncestorOfType<Button>(includeSelf: true) is not null) return;
                _trackedViewModel?.OpenIntegrationPopupCommand.Execute(key);
            };
        }

        PillDialogHost.PrepareInnerCard(IntegrationPopupDim, IntegrationPopupCard);
        _integrationCardPrepared = true;
        // Hidden once the close has faded the card out (no timer: it ends with the motion).
        IntegrationPopupCard.PropertyChanged += (_, e) =>
        {
            if (e.Property == OpacityProperty && _trackedViewModel?.OpenIntegration is null && IntegrationPopupCard.Opacity <= 0)
                HideIntegrationLayer();
        };
        // A click on the dim around the card closes it.
        IntegrationPopupDim.PointerPressed += (_, e) =>
        {
            e.Handled = true;
            _trackedViewModel?.CloseIntegrationPopupCommand.Execute(null);
        };
        // Esc closes it (MainWindow does the same when the focus is outside the card).
        IntegrationPopupLayer.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape || e.KeyModifiers != KeyModifiers.None || _trackedViewModel is not { IsIntegrationPopupOpen: true } vm) return;
            e.Handled = true;
            vm.CloseIntegrationPopupCommand.Execute(null);
        };
        // A form's action or field that had the focus folds away once it has run (Create, Connect):
        // the focus went nowhere, so the card takes it and Tab and Esc keep working in the pop-up.
        IntegrationPopupCard.LostFocus += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            if (_trackedViewModel is not { IsIntegrationPopupOpen: true }) return;
            if (TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is null)
                IntegrationPopupCard.Focus(NavigationMethod.Unspecified);
        }, DispatcherPriority.Loaded);
    }

    private static void LayoutIntegrationTiles(Avalonia.Controls.Primitives.UniformGrid grid, double width)
    {
        if (width <= 0) return;
        var columns = IntegrationColumnsFor(width);
        if (grid.Columns != columns) grid.Columns = columns;
    }

    private void OnOpenIntegrationChanged(string? key)
    {
        if (key is not null)
        {
            _integrationOpener = key;
            _shownIntegration = key;
            foreach (var (k, _, page, _) in PopupParts()) page.IsVisible = k == key;
            ShowIntegrationCard(true);
            Dispatcher.UIThread.Post(() =>
            {
                if (_trackedViewModel?.OpenIntegration == key) FocusFirstInIntegrationPopup(key);
            }, DispatcherPriority.Loaded);
            return;
        }

        ShowIntegrationCard(false);
        var opener = _integrationOpener;
        _integrationOpener = null;
        if (opener is null) return;
        var button = PopupParts().FirstOrDefault(p => p.Key == opener).Button;
        Dispatcher.UIThread.Post(() =>
        {
            if (_trackedViewModel?.OpenIntegration is null && button is { IsEffectivelyVisible: true })
                button.Focus(NavigationMethod.Unspecified);
        }, DispatcherPriority.Loaded);
    }

    private void ShowIntegrationCard(bool show)
    {
        var generation = ++_integrationGeneration;
        if (MotionOff)
        {
            // Reduce motion: there and gone at once.
            IntegrationPopupDim.Transitions = null;
            IntegrationPopupCard.Transitions = null;
            _integrationCardPrepared = false;
            IntegrationPopupDim.Opacity = show ? 1 : 0;
            IntegrationPopupCard.Opacity = show ? 1 : 0;
            IntegrationPopupCard.RenderTransform = TransformOperations.Identity;
            if (show) IntegrationPopupLayer.IsVisible = true;
            else HideIntegrationLayer();
            return;
        }

        if (show)
        {
            if (!_integrationCardPrepared)
            {
                PillDialogHost.PrepareInnerCard(IntegrationPopupDim, IntegrationPopupCard);
                _integrationCardPrepared = true;
            }
            IntegrationPopupLayer.IsVisible = true;
            // A transition on a control not drawn yet jumps to its end (DiscardQuestion, 12-11):
            // drawn once at its hidden pose first, it moves after that frame.
            Dispatcher.UIThread.Post(() =>
            {
                if (generation != _integrationGeneration) return;
                PillDialogHost.AnimateInnerCard(IntegrationPopupDim, IntegrationPopupCard, show: true);
            }, DispatcherPriority.Loaded);
            return;
        }

        if (!_integrationCardPrepared)
        {
            HideIntegrationLayer();
            return;
        }
        PillDialogHost.AnimateInnerCard(IntegrationPopupDim, IntegrationPopupCard, show: false);
        // Closed before it began to fade in: nothing to fade out.
        if (IntegrationPopupCard.Opacity <= 0) HideIntegrationLayer();
    }

    private void HideIntegrationLayer()
    {
        if (_trackedViewModel?.OpenIntegration is not null) return;
        IntegrationPopupLayer.IsVisible = false;
        foreach (var (_, _, page, _) in PopupParts()) page.IsVisible = false;
        _shownIntegration = null;
    }

    /// <summary>A sign-in form: its first field (a box or the server type). A page of options:
    /// the card itself, so Tab goes on to its first control and Esc works, with no ring drawn on
    /// a switch or a picker that nobody chose (a picker's ring reads as an error).</summary>
    private void FocusFirstInIntegrationPopup(string key)
    {
        var page = PopupParts().FirstOrDefault(p => p.Key == key).Page;
        if (page is null) return;
        bool Usable(InputElement c) => c.Focusable && c.IsEffectivelyVisible && c.IsEffectivelyEnabled;
        var fields = page.GetVisualDescendants().OfType<InputElement>()
            .Where(c => c is TextBox or ComboBox && Usable(c)).ToList();
        if (fields.Any(f => f is TextBox)) fields[0].Focus(NavigationMethod.Unspecified);
        else IntegrationPopupCard.Focus(NavigationMethod.Unspecified);
    }

    /// <summary>"Use your own server": the address field it shows takes the focus.</summary>
    private void FocusListenBrainzServerField()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (ListenBrainzApiUrlBox.IsEffectivelyVisible) ListenBrainzApiUrlBox.Focus(NavigationMethod.Unspecified);
        }, DispatcherPriority.Loaded);
    }
}
