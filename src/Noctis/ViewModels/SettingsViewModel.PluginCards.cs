using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Noctis.Helpers;
using Noctis.Localization;
using Noctis.Services;
using Noctis.Services.Plugins;

namespace Noctis.ViewModels;

/// <summary>
/// Settings → Plugins as a card grid: "Official Noctis plugins" (listed under author Noctis, the
/// verified mark) and "Community plugins" (other listings plus whatever the user installed that is
/// not a verified official copy). A search box filters both; a card opens the plugin's own page.
/// </summary>
public partial class SettingsViewModel
{
    /// <summary>Official cards that match the search, in list order.</summary>
    public ObservableCollection<PluginCardItem> OfficialCards { get; } = new();
    /// <summary>Community cards that match the search: listed ones first, then installed ones.</summary>
    public ObservableCollection<PluginCardItem> CommunityCards { get; } = new();

    /// <summary>Every card by key, matching the search or not (the detail page may outlive a filter).</summary>
    private readonly Dictionary<string, PluginCardItem> _pluginCards = new(StringComparer.Ordinal);
    private readonly List<PluginCardItem> _pluginCardOrder = new();

    /// <summary>The search box above both sections.</summary>
    [ObservableProperty] private string _pluginSearchText = string.Empty;

    /// <summary>Cards per row, set by the view from the page width (SettingsView.LayoutPluginGrid).</summary>
    [ObservableProperty] private int _pluginGridColumns = 3;

    /// <summary>The plugin whose page is open, or null for the grid.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsPluginDetailOpen), nameof(IsPluginGridVisible), nameof(IsPluginPageVisible))]
    private PluginCardItem? _selectedPluginCard;

    public bool IsPluginDetailOpen => SelectedPluginCard is not null;
    public bool IsPluginGridVisible => SelectedPluginCard is null;
    /// <summary>The plugin's page shows: a card is open and none of its views is open over it.</summary>
    public bool IsPluginPageVisible => IsPluginDetailOpen && !IsPluginViewOpen;

    /// <summary>The plugin view shown in place of its plugin's page ("Open Album Town"), or null.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsPluginViewOpen), nameof(IsPluginPageVisible), nameof(PluginViewName), nameof(PluginViewBackName))]
    private PluginViewEntry? _openPluginViewEntry;

    /// <summary>The control the plugin made for <see cref="OpenPluginViewEntry"/>.</summary>
    [ObservableProperty] private Avalonia.Controls.Control? _pluginViewContent;

    public bool IsPluginViewOpen => OpenPluginViewEntry is not null;
    /// <summary>The Back pill's text: the plugin's name, empty with no view open (the path through a
    /// null OpenPluginViewEntry logged a binding warning every time Settings opened).</summary>
    public string PluginViewName => OpenPluginViewEntry?.PluginName ?? string.Empty;
    /// <summary>The view's Back pill, for screen readers ("Back to A-B Loop"); it shows the plugin's name.</summary>
    public string PluginViewBackName => OpenPluginViewEntry is { } view ? Loc.T("Plugins.View.Back", view.PluginName) : "";

    /// <summary>Set while a view is shown here: what its <see cref="PluginViewEntry.Reactivate"/> is.</summary>
    private Func<bool>? _pluginViewReactivate;

    partial void OnSelectedPluginCardChanged(PluginCardItem? value) => LeavePluginView();

    public bool HasOfficialCards => OfficialCards.Count > 0;
    public bool HasCommunityCards => CommunityCards.Count > 0;
    private bool IsSearchingPlugins => PluginSearchText.Trim().Length > 0;
    /// <summary>No listing came back at all (not a search miss).</summary>
    public bool ShowOfficialEmpty => !IsSearchingPlugins && HasNoOfficialPlugins && !_pluginCardOrder.Any(c => c.IsOfficialListing);
    /// <summary>Nothing installed or listed from the community yet (not a search miss).</summary>
    public bool ShowCommunityEmpty => !IsSearchingPlugins && !_pluginCardOrder.Any(c => !c.IsOfficialListing);
    /// <summary>A search that matched nothing in either section, nor a Built-in Feature's name.</summary>
    public bool ShowNoPluginMatches => IsSearchingPlugins && OfficialCards.Count == 0 && (!ShowCommunityPlugins || CommunityCards.Count == 0)
                                       && !ShowBuiltInFeatures;
    public bool ShowOfficialSection => HasOfficialCards || ShowOfficialEmpty;
    /// <summary>The Community switch off hides the whole section (the host's state, so it doesn't
    /// show while the turn-on confirmation is still open).</summary>
    public bool ShowCommunitySection => ShowCommunityPlugins && (HasCommunityCards || ShowCommunityEmpty);
    private bool ShowCommunityPlugins => Plugins?.CommunityPluginsEnabled == true;
    public string OfficialCountText => OfficialCards.Count.ToString(CultureInfo.CurrentCulture);
    public string CommunityCountText => CommunityCards.Count.ToString(CultureInfo.CurrentCulture);

    partial void OnPluginSearchTextChanged(string value) => ApplyPluginFilter();

    partial void OnIsOfficialPluginsLoadingChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowOfficialEmpty));
        OnPropertyChanged(nameof(ShowOfficialSection));
    }

    [RelayCommand]
    private void OpenPluginCard(PluginCardItem? card)
    {
        if (card is null) return;
        SelectedPluginCard = card;
    }

    [RelayCommand]
    private void ClosePluginDetail() => SelectedPluginCard = null;

    // ── A plugin's own view, in place of its page ──
    // "Open Album Town" swaps the plugin's page for the view, inside the Settings card (owner
    // 10-29: the separate window looked choppy); the pop-out button still opens the window. One
    // live control per view: while its window is open, Open brings that window forward instead
    // (PluginHost.OpenView asks Reactivate first), and while it is shown here, a plugin's own
    // OpenView finds it already up. The view leaves (its control released like a closed window's)
    // on Back, pop-out, another plugin or tab, Settings closing, or the plugin withdrawing it.

    /// <summary>API 1.3: a plugin's own view ("Open Album Town"), shown in place of the plugin's page.</summary>
    [RelayCommand]
    private void OpenPluginView(PluginViewEntry? view)
    {
        if (view is null || Plugins is not { } host) return;
        LeavePluginView();
        host.OpenView(view, ShowPluginViewInPlace);
    }

    private bool ShowPluginViewInPlace(PluginViewEntry view, Avalonia.Controls.Control content)
    {
        _pluginViewReactivate = static () => true; // already on screen: Settings is open on it
        view.Reactivate = _pluginViewReactivate;
        view.Withdrawn += OnOpenPluginViewWithdrawn;
        PluginViewContent = content;
        OpenPluginViewEntry = view;
        return true;
    }

    private void OnOpenPluginViewWithdrawn(object? sender, EventArgs e)
    {
        if (ReferenceEquals(sender, OpenPluginViewEntry)) LeavePluginView();
    }

    /// <summary>Back: the plugin's page again.</summary>
    [RelayCommand]
    private void ClosePluginView() => LeavePluginView();

    /// <summary>"Open in its own window": the view leaves the page and opens in PluginViewWindow,
    /// for something to keep open while browsing (A-B Loop).</summary>
    [RelayCommand]
    private void PopOutPluginView()
    {
        if (OpenPluginViewEntry is not { } view) return;
        LeavePluginView();
        view.Open();
    }

    /// <summary>
    /// Closes the in-place view as PluginViewWindow does when it closes: unhooks Withdrawn and
    /// Reactivate and lets go of the control, so its DetachedFromVisualTree runs (timers stop) and
    /// nothing here keeps the plugin's load context alive. No-op when no view is open.
    /// </summary>
    internal void LeavePluginView()
    {
        if (OpenPluginViewEntry is not { } view) return;
        view.Withdrawn -= OnOpenPluginViewWithdrawn;
        if (ReferenceEquals(view.Reactivate, _pluginViewReactivate)) view.Reactivate = null;
        _pluginViewReactivate = null;
        OpenPluginViewEntry = null;
        PluginViewContent = null;
    }

    // ── From the sidebar ──
    // A plugin screen's sidebar entry opens it where "Open Album Town" does: in place of the
    // plugin's page, so Back leads to the page and the sheet closes like any Settings visit.

    /// <summary>
    /// Readies Settings to show <paramref name="view"/> (Plugins tab, the plugin's page, the view
    /// in its place). False when the caller should not open the sheet: the view is gone, or it is
    /// already open in its own window (that window comes forward instead).
    /// </summary>
    internal bool ShowPluginViewFromSidebar(PluginViewEntry view)
    {
        if (Plugins is not { } host || view.IsWithdrawn) return false;
        if (ReferenceEquals(OpenPluginViewEntry, view)) return true; // already up: just the sheet
        if (view.Reactivate is { } reactivate && !ReferenceEquals(reactivate, _pluginViewReactivate) && reactivate()) return false;
        if (!OpenPluginPageFor(view.Plugin)) return false;
        LeavePluginView();
        host.OpenView(view, ShowPluginViewInPlace);
        return ReferenceEquals(OpenPluginViewEntry, view);
    }

    /// <summary>Settings › Plugins on <paramref name="plugin"/>'s page (the sidebar entry's Plugin
    /// Settings). False when it has no card (not installed any more).</summary>
    internal bool OpenPluginPageFor(LoadedPlugin plugin)
    {
        if (SelectedSettingsTab != TabPlugins) SelectedSettingsTab = TabPlugins;
        if (_pluginCardOrder.FirstOrDefault(c => ReferenceEquals(c.Installed, plugin)) is not { } card) return false;
        if (ReferenceEquals(SelectedPluginCard, card)) LeavePluginView();
        else SelectedPluginCard = card;
        return true;
    }

    [RelayCommand]
    private void ClearPluginSearch() => PluginSearchText = string.Empty;

    [RelayCommand]
    private void OpenPluginHomepage(PluginCardItem? card)
    {
        if (card?.Homepage is { Length: > 0 } url) PlatformHelper.OpenUrl(url);
    }

    /// <summary>
    /// One card per listing (keyed by id) and one per installed plugin that no listing took. A copy
    /// with a listed id is that listing's card (an unverified copy of an official plugin shows there
    /// as a local copy, never as a second, community card). Cards are reused across
    /// refreshes so an open detail page and the card containers survive a list reload.
    /// </summary>
    private void SyncPluginCards()
    {
        var wanted = new List<PluginCardItem>();
        foreach (var listing in OfficialPlugins)
        {
            var card = CardFor("l:" + listing.Entry.Id.ToLowerInvariant());
            card.SetSource(listing, null);
            wanted.Add(card);
        }
        foreach (var plugin in CustomPlugins)
        {
            var card = CardFor("p:" + plugin.Id.ToLowerInvariant() + "|" + plugin.Directory);
            card.SetSource(null, plugin);
            wanted.Add(card);
        }

        foreach (var stale in _pluginCards.Values.Except(wanted).ToList())
        {
            stale.SetSource(null, null);
            _pluginCards.Remove(stale.Key);
        }
        _pluginCardOrder.Clear();
        _pluginCardOrder.AddRange(wanted);

        foreach (var card in wanted) EnsureCardIcon(card);
        if (SelectedPluginCard is { } open && !_pluginCards.ContainsKey(open.Key)) SelectedPluginCard = null;
        ApplyPluginFilter();
    }

    /// <summary>The cards' pill, "by" line and button text are built with Loc.T: re-read after a
    /// language switch (RelabelCachedStrings). The list is fetched once a session, so nothing
    /// else rebuilds them.</summary>
    private void RelabelPluginCards()
    {
        foreach (var item in OfficialPlugins) item.Relabel();
        foreach (var card in _pluginCards.Values) card.Relabel();
    }

    private PluginCardItem CardFor(string key)
    {
        if (!_pluginCards.TryGetValue(key, out var card)) _pluginCards[key] = card = new PluginCardItem(key);
        return card;
    }

    /// <summary>Puts the matching cards in each section, in place (moves, no Clear). Installed
    /// plugins lead each section (Discord feedback 11-03: new listings buried them); OrderBy is
    /// stable, so within each half the list's order holds.</summary>
    private void ApplyPluginFilter()
    {
        var terms = PluginSearchText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        SyncList(OfficialCards, _pluginCardOrder.Where(c => c.IsOfficialListing && c.Matches(terms))
            .OrderBy(c => !c.IsInstalled).ToList());
        // Community: listed ones (the list's order), then what the user added (the host's order);
        // installed ones of both first.
        SyncList(CommunityCards, _pluginCardOrder.Where(c => !c.IsOfficialListing && c.IsListed && c.Matches(terms))
            .Concat(_pluginCardOrder.Where(c => !c.IsOfficialListing && !c.IsListed && c.Matches(terms)))
            .OrderBy(c => !c.IsInstalled).ToList());
        foreach (var name in new[]
                 {
                     nameof(HasOfficialCards), nameof(HasCommunityCards), nameof(ShowOfficialEmpty), nameof(ShowCommunityEmpty),
                     nameof(ShowNoPluginMatches), nameof(ShowOfficialSection), nameof(ShowCommunitySection),
                     nameof(OfficialCountText), nameof(CommunityCountText),
                 })
            OnPropertyChanged(name);
    }

    private static void SyncList<T>(ObservableCollection<T> target, IList<T> wanted) where T : class
    {
        for (var i = target.Count - 1; i >= 0; i--)
            if (!wanted.Contains(target[i])) target.RemoveAt(i);
        for (var i = 0; i < wanted.Count; i++)
        {
            var at = target.IndexOf(wanted[i]);
            if (at == i) continue;
            if (at < 0) target.Insert(i, wanted[i]);
            else target.Move(at, i);
        }
    }

    // ── Icons ──

    /// <summary>
    /// The card's picture: the installed copy's plugin.json "icon" first, then the listing's (built
    /// into the app, else fetched once), else the letter tile the card draws itself.
    /// </summary>
    private void EnsureCardIcon(PluginCardItem card)
    {
        var installedIcon = card.Installed?.IconPath;
        var entry = card.Listing?.Entry;
        string? key = installedIcon is not null ? "f:" + installedIcon + "|" + SafeWriteTicks(installedIcon)
            : entry is { IconPath: not null } or { IconUri: not null } ? "l:" + entry.Id + "|" + entry.Version + "|" + (entry.IconPath ?? entry.IconUri!.AbsoluteUri)
            : null;
        if (key == card.IconKey) return;
        card.IconKey = key;
        card.SetIcon(null);
        if (key is null) return;

        if (installedIcon is not null)
        {
            card.SetIcon(PluginIconImages.LoadFile(installedIcon));
            return;
        }
        if (entry!.IconPath is { } rel && PluginCatalog.ReadEmbeddedIcon(rel) is { } builtIn)
        {
            card.SetIcon(PluginIconImages.Decode(builtIn));
            return;
        }
        if (PluginCatalogClient is not { } client) return;
        _ = Task.Run(async () =>
        {
            var bytes = await client.LoadIconAsync(entry).ConfigureAwait(false);
            if (bytes is null) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (card.IconKey == key) card.SetIcon(PluginIconImages.Decode(bytes));
            });
        });
    }

    private static long SafeWriteTicks(string path)
    {
        try { return File.GetLastWriteTimeUtc(path).Ticks; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
    }
}

/// <summary>A decoded plugin icon and the colour its card is tinted with.</summary>
internal sealed record PluginIconImage(Bitmap Bitmap, Color? Average);

/// <summary>Decodes plugin icons (PNG, at most 512 KB) for the cards; any failure is "no icon".</summary>
internal static class PluginIconImages
{
    /// <summary>Decoded width: the detail page shows the icon at 88 DIP, up to 2x on a HiDPI screen.</summary>
    internal const int DecodeWidth = 176;

    public static PluginIconImage? LoadFile(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > PluginCatalog.MaxIconBytes) return null;
            return Decode(File.ReadAllBytes(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    public static PluginIconImage? Decode(byte[] bytes)
    {
        if (bytes.Length == 0 || bytes.Length > PluginCatalog.MaxIconBytes || !PluginCatalogClient.IsPng(bytes)) return null;
        try
        {
            using var ms = new MemoryStream(bytes);
            var bitmap = Bitmap.DecodeToWidth(ms, DecodeWidth, BitmapInterpolationMode.HighQuality);
            return new PluginIconImage(bitmap, AverageColor(bytes));
        }
        catch (Exception ex)
        {
            DebugLogger.Warn(DebugLogger.Category.State, "Plugins.Icon", $"{ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    /// <summary>The icon's mean colour over its opaque pixels (an 8 px decode), for the card's tint.</summary>
    private static Color? AverageColor(byte[] bytes)
    {
        try
        {
            using var ms = new MemoryStream(bytes);
            using var small = Bitmap.DecodeToWidth(ms, 8, BitmapInterpolationMode.MediumQuality);
            var size = small.PixelSize;
            var stride = size.Width * 4;
            var buffer = Marshal.AllocHGlobal(stride * size.Height);
            try
            {
                small.CopyPixels(new PixelRect(size), buffer, stride * size.Height, stride);
                var data = new byte[stride * size.Height];
                Marshal.Copy(buffer, data, 0, data.Length);
                var rgba = small.Format == PixelFormats.Rgba8888;
                double r = 0, g = 0, b = 0, n = 0;
                for (var i = 0; i + 3 < data.Length; i += 4)
                {
                    var a = data[i + 3];
                    if (a < 128) continue;
                    var c0 = data[i] * 255.0 / a;
                    var c2 = data[i + 2] * 255.0 / a;
                    r += rgba ? c0 : c2;
                    g += data[i + 1] * 255.0 / a;
                    b += rgba ? c2 : c0;
                    n++;
                }
                if (n == 0) return null;
                return Color.FromRgb((byte)Math.Clamp(r / n, 0, 255), (byte)Math.Clamp(g / n, 0, 255), (byte)Math.Clamp(b / n, 0, 255));
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        catch (Exception) { return null; }
    }
}

/// <summary>
/// The letter tile a plugin without an icon gets: its initials on a gradient picked from its name,
/// so the same plugin always has the same colour (FNV-1a, not string.GetHashCode, which changes
/// every run).
/// </summary>
public static class PluginMonogram
{
    /// <summary>(top, bottom) gradient stops, one hue each, all dark enough for white letters.</summary>
    internal static readonly (Color Top, Color Bottom)[] Palette =
    {
        (Color.Parse("#F87171"), Color.Parse("#B91C1C")),
        (Color.Parse("#FB923C"), Color.Parse("#C2410C")),
        (Color.Parse("#EAB308"), Color.Parse("#A16207")),
        (Color.Parse("#4ADE80"), Color.Parse("#15803D")),
        (Color.Parse("#2DD4BF"), Color.Parse("#0F766E")),
        (Color.Parse("#60A5FA"), Color.Parse("#1D4ED8")),
        (Color.Parse("#A78BFA"), Color.Parse("#6D28D9")),
        (Color.Parse("#F472B6"), Color.Parse("#BE185D")),
    };

    public static int PaletteIndex(string name)
    {
        uint hash = 2166136261;
        foreach (var ch in name.Trim().ToLowerInvariant())
        {
            hash ^= ch;
            hash *= 16777619;
        }
        return (int)(hash % (uint)Palette.Length);
    }

    /// <summary>"Album Town" → "AT", "Mixxx" → "M", "" → "?".</summary>
    public static string Initials(string name)
    {
        var words = name.Split(new[] { ' ', '-', '_', '.' }, StringSplitOptions.RemoveEmptyEntries)
            .Where(w => char.IsLetterOrDigit(w, 0)).ToList();
        if (words.Count == 0) return "?";
        var first = StringInfo.GetNextTextElement(words[0]).ToUpperInvariant();
        return words.Count > 1 ? first + StringInfo.GetNextTextElement(words[1]).ToUpperInvariant() : first;
    }

    public static IBrush Brush(string name)
    {
        var (top, bottom) = Palette[PaletteIndex(name)];
        return new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0.2, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0.8, 1, RelativeUnit.Relative),
            GradientStops = { new GradientStop(top, 0), new GradientStop(bottom, 1) },
        };
    }
}

/// <summary>
/// One card on the Plugins page: a listing (with its installed copy, if verified for an official
/// listing) or an installed plugin no listing took. Everything the card and the detail page show.
/// </summary>
public sealed partial class PluginCardItem : ObservableObject
{
    private OfficialPluginItem? _watchedListing;
    private LoadedPlugin? _watchedPlugin;

    internal PluginCardItem(string key) => Key = key;

    internal string Key { get; }
    /// <summary>Where the current picture came from; starts as "never set" so a card without any
    /// icon still gets its letter-tile tint on the first sync.</summary>
    internal string? IconKey { get; set; } = "\0";

    public OfficialPluginItem? Listing { get; private set; }
    /// <summary>The installed plugin of a card that has no listing.</summary>
    public LoadedPlugin? Local { get; private set; }

    /// <summary>The installed copy this card manages: its switch, settings, views and Remove.</summary>
    public LoadedPlugin? Installed => Listing is not null ? Listing.Installed : Local;
    public bool IsInstalled => Installed is not null;
    public bool IsListed => Listing is not null;
    /// <summary>Added by the user (from a file or the folder), not one of the plugins listed in
    /// Noctis: the user may always remove it, on release builds too (owner 10-29).</summary>
    public bool IsUserAdded => Listing is null && Local is not null;
    /// <summary>An official listing (author Noctis on plugins/index.json): the card sits in the
    /// Official section, whatever copy is installed.</summary>
    public bool IsOfficialListing => Listing?.IsOfficial == true;
    /// <summary>A copy with an official listing's id that was not checked against the list (from a
    /// file, a hand-copied build, or a zip rebuilt since): "Local copy", no verified mark.</summary>
    public bool IsLocalCopy => Listing?.HasUnverifiedCopy == true;
    /// <summary>The verified mark: an official listing, not installed or installed as its verified
    /// copy. An installed zip is never official on its own say, see PluginHost.IsVerifiedOfficial.</summary>
    public bool IsOfficial => IsOfficialListing && !IsLocalCopy;

    public string Id => Listing?.Entry.Id ?? Local?.Id ?? "";
    public string Name => Listing?.Name ?? Local?.Name ?? "";
    public string Author => Listing is not null ? Listing.Entry.Author : Local?.Author ?? "";
    /// <summary>"by heartached" / "by Jafezy JD"; a plugin that names nobody reads "Community plugin".
    /// Official plugins keep author "Noctis" (the trust check) but credit their maker (owner 10-29);
    /// only a verified listing gets that name, never a zip that merely says "Noctis".</summary>
    public string ByLine => IsOfficial ? Loc.T("Plugins.Get.By", PluginTrust.OfficialMaker)
        : IsLocalCopy ? Loc.T("Plugins.Card.LocalCopy")
        : Author.Trim().Length > 0 ? Loc.T("Plugins.Get.By", Author.Trim()) : Loc.T("Plugins.Card.NoAuthor");
    public string Description => Listing is { Description.Length: > 0 } l ? l.Description : Local?.Description ?? "";
    public bool HasDescription => Description.Length > 0;
    public string Version => Listing?.Version ?? Local?.Version ?? "";
    public string VersionText => Version.Length > 0 ? Loc.T("Plugins.Detail.Version", Version) : "";
    public bool HasVersion => Version.Length > 0;
    public string? Homepage => Installed?.Homepage ?? Listing?.Entry.Homepage;
    public bool HasHomepage => !string.IsNullOrEmpty(Homepage);
    public bool IsRestricted => Installed?.IsRestricted == true;
    /// <summary>"by Jafezy JD · v1.2.1": the header's one line under the name.</summary>
    public string MetaLine => HasVersion ? ByLine + " · " + VersionText : ByLine;
    /// <summary>The short line under the page's switch, only when something is wrong: why it can't
    /// run, or the problem. A plugin that runs fine has none (owner 10-29: no long subtitle).</summary>
    public string EnableLine => Installed is not { } p ? ""
        : p.IsRestricted ? Loc.T(IsLocalCopy ? "Plugins.Detail.LocalCopyRestrictedLine" : "Plugins.Detail.RestrictedLine")
        : p.ShowStatusBadge ? p.StatusText
        : "";
    public bool HasEnableLine => EnableLine.Length > 0;
    /// <summary>Not installed: Install (or Replace, Retry, Cancel while it downloads) sits at the
    /// header's top-right, where an installed plugin has its "..." (owner 10-29).</summary>
    public bool ShowCornerButton => !IsInstalled && Listing?.ShowButton == true;
    /// <summary>Installed with something to do (Update, Cancel): the button sits under the
    /// description, beside "Open X".</summary>
    public bool ShowInlineButton => IsInstalled && Listing?.ShowButton == true;
    /// <summary>The row under the description has something: Update or Cancel. The plugin's own
    /// views ("Open Album Town") sit top-right beside "..." (owner 10-29).</summary>
    public bool HasHeaderActions => ShowInlineButton;
    /// <summary>The header's "..." (homepage, the plugin's folder): installed plugins only. A plugin
    /// that is not installed has its Install button in that corner instead.</summary>
    public bool HasMoreMenu => IsInstalled;

    /// <summary>The permissions line is open to the full list.</summary>
    [ObservableProperty] private bool _isPermissionsExpanded;

    [RelayCommand]
    private void TogglePermissions() => IsPermissionsExpanded = !IsPermissionsExpanded;

    /// <summary>The small pill in the card's corner, on every card: Installing, Update, On, Off,
    /// Blocked (Community plugins off), a problem (Failed, ...), or for a listing not installed yet
    /// Not installed / Needs newer Noctis / Not for this OS.</summary>
    public string ChipText
    {
        get
        {
            if (Listing is { IsBusy: true }) return Loc.T("Plugins.Card.Installing");
            if (Listing is { State: OfficialPluginState.Update }) return Loc.T("Plugins.Get.Update");
            if (Installed is not { } p)
                return Listing?.State switch
                {
                    null => "",
                    OfficialPluginState.NeedsNewerApp => Loc.T("Plugins.Card.NeedsNewerApp"),
                    OfficialPluginState.NotForThisOs => Loc.T("Plugins.Card.NotForThisOs"),
                    _ => Loc.T("Plugins.Card.NotInstalled"),
                };
            if (p.ShowStatusBadge) return p.StatusText;
            if (p.IsRestricted) return Loc.T("Plugins.Card.Blocked");
            return p.IsEnabled ? Loc.T("Plugins.Card.On") : Loc.T("Plugins.Card.Off");
        }
    }
    public bool HasChip => ChipText.Length > 0;
    /// <summary>On and Update read in the accent; Off and problems stay quiet.</summary>
    public bool ChipIsAccent => Listing is { State: OfficialPluginState.Update } || Installed is { IsEnabled: true, IsRestricted: false, ShowStatusBadge: false };

    /// <summary>What a screen reader says for the card: name, maker and what kind of plugin it is.</summary>
    public string AccessibleName => IsOfficial
        ? Loc.T("Plugins.Card.A11yOfficial", Name)
        : IsLocalCopy ? Loc.T("Plugins.Card.A11yLocalCopy", Name)
        : Author.Trim().Length > 0 ? Loc.T("Plugins.Card.A11yCommunity", Name, Author.Trim()) : Loc.T("Plugins.Card.A11yCommunityNoAuthor", Name);

    // ── Picture ──

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasIcon), nameof(ShowMonogram))]
    private Bitmap? _icon;

    [ObservableProperty] private IBrush _tintBrush = Brushes.Transparent;

    public bool HasIcon => Icon is not null;
    public bool ShowMonogram => Icon is null;
    public string Monogram => PluginMonogram.Initials(Name);
    public IBrush MonogramBrush => PluginMonogram.Brush(Name);
    /// <summary>Which palette entry the letter tile uses (tests).</summary>
    public int MonogramPaletteIndex => PluginMonogram.PaletteIndex(Name);

    internal void SetIcon(PluginIconImage? image)
    {
        Icon = image?.Bitmap;
        var tint = image?.Average ?? PluginMonogram.Palette[PluginMonogram.PaletteIndex(Name)].Top;
        // The integrations-list look: a faint wash of the plugin's colour from the top corner.
        TintBrush = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0.85, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(0x26, tint.R, tint.G, tint.B), 0),
                new GradientStop(Color.FromArgb(0x00, tint.R, tint.G, tint.B), 0.75),
            },
        };
    }

    internal bool Matches(IReadOnlyList<string> terms)
    {
        foreach (var term in terms)
            if (!(Name.Contains(term, StringComparison.CurrentCultureIgnoreCase)
                  || Author.Contains(term, StringComparison.CurrentCultureIgnoreCase)
                  || Description.Contains(term, StringComparison.CurrentCultureIgnoreCase)
                  || Id.Contains(term, StringComparison.OrdinalIgnoreCase)))
                return false;
        return true;
    }

    internal void SetSource(OfficialPluginItem? listing, LoadedPlugin? local)
    {
        Listing = listing;
        Local = local;
        Rewire();
        RaiseAll();
    }

    private void Rewire()
    {
        if (_watchedListing is not null) _watchedListing.PropertyChanged -= OnSourceChanged;
        if (_watchedPlugin is not null) _watchedPlugin.PropertyChanged -= OnSourceChanged;
        _watchedListing = Listing;
        _watchedPlugin = Installed;
        if (_watchedListing is not null) _watchedListing.PropertyChanged += OnSourceChanged;
        if (_watchedPlugin is not null) _watchedPlugin.PropertyChanged += OnSourceChanged;
    }

    private void OnSourceChanged(object? sender, PropertyChangedEventArgs e)
    {
        // The listing's installed copy changed: follow the new one.
        if (ReferenceEquals(sender, _watchedListing) && e.PropertyName == nameof(OfficialPluginItem.Installed)) Rewire();
        RaiseAll();
    }

    private static readonly string[] Derived =
    {
        nameof(Listing), nameof(Local), nameof(Installed), nameof(IsInstalled), nameof(IsUserAdded), nameof(IsListed), nameof(IsOfficial),
        nameof(IsOfficialListing), nameof(IsLocalCopy),
        nameof(Id), nameof(Name), nameof(Author), nameof(ByLine), nameof(Description), nameof(HasDescription),
        nameof(Version), nameof(VersionText), nameof(HasVersion), nameof(Homepage), nameof(HasHomepage), nameof(IsRestricted), nameof(EnableLine),
        nameof(MetaLine), nameof(HasEnableLine), nameof(HasMoreMenu), nameof(HasHeaderActions),
        nameof(ShowCornerButton), nameof(ShowInlineButton),
        nameof(ChipText), nameof(HasChip), nameof(ChipIsAccent), nameof(AccessibleName),
        nameof(Monogram), nameof(MonogramBrush), nameof(MonogramPaletteIndex),
    };

    private void RaiseAll()
    {
        foreach (var name in Derived) OnPropertyChanged(name);
    }

    /// <summary>A language switch: every line built with Loc.T again.</summary>
    internal void Relabel() => RaiseAll();
}
