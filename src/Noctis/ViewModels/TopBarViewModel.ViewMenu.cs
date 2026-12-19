using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Noctis.Localization;

namespace Noctis.ViewModels;

/// <summary>One picture tile of the top-right View menu: a view the page has.</summary>
public partial class ViewTile : ObservableObject
{
    public ViewTile(string key, string label, string iconKey)
    {
        Key = key;
        Label = label;
        IconKey = iconKey;
    }

    /// <summary>"grid", "carousel", "list", "page" (the page's own view) or "coverflow".</summary>
    public string Key { get; }
    public string Label { get; }
    /// <summary>A geometry key in Icons.axaml, or a sidebar bitmap key (the page tile).</summary>
    public string IconKey { get; }

    [ObservableProperty] private bool _isSelected;
}

/// <summary>
/// The one View button in the top-right corner (owner 12-17, design A): it wears the icon of
/// the view in use, names it in its tooltip and opens the same menu on every page, a View row
/// of picture tiles (the views this page really has, plus Cover Flow where it is offered),
/// then only the options of the view in use. It replaced the Library / Cover Flow toggle, the
/// Albums grid / carousel toggle and the Albums, Artists, Genres and Cover Flow layout menus.
/// </summary>
public partial class TopBarViewModel
{
    public TopBarViewModel()
    {
        PropertyChanged += OnViewMenuInputChanged;
        RebuildViewTiles();
    }

    /// <summary>The section the page belongs to ("albums", "artists", "songs", …), set with the
    /// Cover Flow toggle; inside Cover Flow it says which page's views the menu offers.</summary>
    [ObservableProperty] private string _viewSection = string.Empty;

    /// <summary>The View row of the menu.</summary>
    public ObservableCollection<ViewTile> ViewTiles { get; } = new();

    /// <summary>The page has more than one view: the button shows.</summary>
    [ObservableProperty] private bool _hasViewMenu;

    /// <summary>The icon of the view in use (the button's face).</summary>
    [ObservableProperty] private string _viewIconKey = "GridViewIcon";

    /// <summary>The name of the view in use (the button's tooltip: "Layout: …").</summary>
    [ObservableProperty] private string _viewLabel = string.Empty;

    /// <summary>Options of the view in use: the Albums grid's switches.</summary>
    [ObservableProperty] private bool _showGridOptions;
    /// <summary>Options of the view in use: the Albums carousel's case styles.</summary>
    [ObservableProperty] private bool _showCarouselOptions;
    /// <summary>Options of the view in use: Cover Flow's Show and Layout rows.</summary>
    public bool ShowCoverFlowOptions => IsCoverFlowMode;
    /// <summary>Options of the view in use: the Songs list's count and its View Options (owner
    /// 12-18: both left the bar for this menu).</summary>
    [ObservableProperty] private bool _showSongsOptions;
    /// <summary>The page is the Songs list with its View Options dialog.</summary>
    private bool HasSongsViewOptions => HasSongsFilters && PageViewOptionsCommand != null;

    /// <summary>What Cover Flow shows ("UpNext" / "Albums"), mirrored by the main window.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PageTitleDisplay))]
    [NotifyPropertyChangedFor(nameof(IsCoverFlowAlbums))]
    private string _coverFlowSourceName = "UpNext";
    public bool IsCoverFlowAlbums => CoverFlowSourceName == "Albums";
    [ObservableProperty] private ICommand? _setCoverFlowSourceCommand;

    /// <summary>Cover Flow's page title: what it shows.</summary>
    public string CoverFlowTitle => Loc.T(IsCoverFlowAlbums ? "Nav.Albums" : "Queue.UpNext");

    private static readonly HashSet<string> ViewMenuInputs = new(StringComparer.Ordinal)
    {
        nameof(IsCoverFlowMode), nameof(HasViewModeToggle), nameof(ViewSection),
        nameof(HasReleaseTypeChips), nameof(AlbumCarouselAvailable), nameof(IsAlbumCarouselView),
        nameof(HasArtistSort), nameof(IsArtistListView), nameof(HasGenreSort), nameof(IsGenreListView),
        nameof(HasSongsFilters), nameof(PageViewOptionsCommand),
    };

    private void OnViewMenuInputChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != null && ViewMenuInputs.Contains(e.PropertyName))
            RebuildViewTiles();
    }

    /// <summary>Whose views the page offers: "albums", "artists", "genres", "page" (one view of
    /// its own) or "" (no View button).</summary>
    internal string ViewKind()
    {
        if (IsCoverFlowMode)
            return ViewSection switch { "albums" => "albums", "artists" => "artists", _ => "page" };
        if (HasReleaseTypeChips) return "albums";
        if (HasArtistSort) return "artists";
        if (HasGenreSort) return "genres";
        // The Songs list keeps its menu without Cover Flow: its View Options live there.
        return HasViewModeToggle || HasSongsViewOptions ? "page" : string.Empty;
    }

    /// <summary>The page tile's icon: the section's own glyph (the sidebar's), else the View glyph.
    /// Folders wears the sidebar's folder too (12-18): Manage Folders beside it has its own
    /// picture now, the folder with a plus.</summary>
    internal static string SectionIconKey(string section) => section switch
    {
        "home" => "HomeIcon",
        "songs" => "SongsIcon",
        "folders" => "FoldersIcon",
        "playlists" => "PlaylistsIcon",
        "favorites" => "FavoritesIcon",
        _ => "ViewIcon",
    };

    private static string SectionTitle(string section) => section.Length == 0
        ? Loc.T("Tab.Library")
        : Loc.T(TabTitleKey(char.ToUpperInvariant(section[0]) + section[1..]));

    private void RebuildViewTiles()
    {
        var kind = ViewKind();
        var tiles = new List<ViewTile>();
        switch (kind)
        {
            case "albums":
                tiles.Add(new ViewTile("grid", Loc.T("Main.AlbumGrid"), "GridViewIcon"));
                // Built-in feature: with the Album Carousel off its tile goes.
                if (AlbumCarouselAvailable)
                    tiles.Add(new ViewTile("carousel", Loc.T("Main.AlbumCarousel"), "AlbumCarouselIcon"));
                break;
            case "artists":
            case "genres":
                tiles.Add(new ViewTile("grid", Loc.T("Main.AlbumGrid"), "GridViewIcon"));
                tiles.Add(new ViewTile("list", Loc.T("Main.ViewList"), "ListViewIcon"));
                break;
            case "page":
            {
                // Without Cover Flow nothing names the section: the Songs list names itself.
                var section = ViewSection.Length == 0 && !HasViewModeToggle && HasSongsViewOptions ? "songs" : ViewSection;
                tiles.Add(new ViewTile("page", SectionTitle(section), SectionIconKey(section)));
                break;
            }
        }
        if (HasViewModeToggle && kind.Length > 0)
            tiles.Add(new ViewTile("coverflow", Loc.T("TopBar.CoverFlow"), "CoverFlowIcon"));

        var current = IsCoverFlowMode ? "coverflow"
            : kind == "albums" ? (IsAlbumCarouselView && AlbumCarouselAvailable ? "carousel" : "grid")
            : kind == "artists" ? (IsArtistListView ? "list" : "grid")
            : kind == "genres" ? (IsGenreListView ? "list" : "grid")
            : "page";

        // Same tiles as before: keep the objects (an open menu does not rebuild its row).
        var same = tiles.Count == ViewTiles.Count;
        for (var i = 0; same && i < tiles.Count; i++)
            same = tiles[i].Key == ViewTiles[i].Key && tiles[i].Label == ViewTiles[i].Label;
        if (!same)
        {
            ViewTiles.Clear();
            foreach (var t in tiles) ViewTiles.Add(t);
        }

        ViewTile? on = null;
        foreach (var t in ViewTiles)
        {
            t.IsSelected = t.Key == current;
            if (t.IsSelected) on = t;
        }
        on ??= ViewTiles.Count > 0 ? ViewTiles[0] : null;
        ViewIconKey = on?.IconKey ?? "ViewIcon";
        ViewLabel = on?.Label ?? string.Empty;
        ShowSongsOptions = !IsCoverFlowMode && kind == "page" && HasSongsViewOptions;
        HasViewMenu = ViewTiles.Count > 1 || ShowSongsOptions;
        ShowGridOptions = !IsCoverFlowMode && kind == "albums" && current == "grid";
        ShowCarouselOptions = !IsCoverFlowMode && kind == "albums" && current == "carousel";
        OnPropertyChanged(nameof(ShowCoverFlowOptions));
    }

    /// <summary>A tile picked: applies at once (the menu stays open for the options).</summary>
    [RelayCommand]
    private void SelectView(string? key)
    {
        if (string.IsNullOrEmpty(key)) return;
        var kind = ViewKind();
        if (key == "coverflow")
        {
            if (!IsCoverFlowMode) SetCoverFlowModeCommand?.Execute(null);
            return;
        }
        // Leaving Cover Flow lands on the page's last view; then the pick applies.
        if (IsCoverFlowMode) SetLibraryModeCommand?.Execute(null);
        switch (kind)
        {
            case "albums" when key is "grid" or "carousel":
                AlbumViewCommand?.Execute(key);
                break;
            case "artists":
                SetArtistViewCommand.Execute(key);
                break;
            case "genres":
                SetGenreViewCommand.Execute(key);
                break;
        }
    }
}
