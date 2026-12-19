using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Noctis.Helpers;
using Noctis.Models;
using Noctis.Services;

namespace Noctis.ViewModels;

/// <summary>
/// ViewModel for the playlists library view.
/// Displays all user-created playlists in a grid similar to albums.
/// </summary>
public partial class LibraryPlaylistsViewModel : ViewModelBase, ISearchable
{
    private readonly SidebarViewModel _sidebar;
    private readonly PlayerViewModel _player;
    private readonly ILibraryService _library;
    private readonly IPersistenceService _persistence;

    private string _currentFilter = string.Empty;
    private bool _isDirty = true;

    [ObservableProperty] private string _searchText = string.Empty;

    /// <summary>True when no playlists exist at all (shows the onboarding hint).</summary>
    [ObservableProperty] private bool _showNoPlaylists;

    /// <summary>True when playlists exist but the active search matched none of them.</summary>
    [ObservableProperty] private bool _showNoResults;

    /// <summary>Saved scroll offset for restoring position after navigation.</summary>
    public double SavedScrollOffset { get; set; }

    /// <summary>All user-created playlists displayed in the grid.</summary>
    public ObservableCollection<Playlist> Playlists => _sidebar.Playlists;

    /// <summary>All playlist nav items with computed artwork (source of truth for display).</summary>
    public ObservableCollection<PlaylistNavItem> PlaylistItems => _sidebar.PlaylistItems;

    /// <summary>Filtered playlists for display (uses PlaylistNavItem for artwork sync with sidebar).</summary>
    public ObservableCollection<PlaylistNavItem> FilteredPlaylists { get; } = new();

    /// <summary>Fires when the user wants to open a playlist's detail view.</summary>
    public event EventHandler<Playlist>? PlaylistOpened;

    public LibraryPlaylistsViewModel(SidebarViewModel sidebar, PlayerViewModel player, ILibraryService library, IPersistenceService persistence)
    {
        _sidebar = sidebar;
        _player = player;
        _library = library;
        _persistence = persistence;

        // Re-filter when the source playlists change
        _sidebar.Playlists.CollectionChanged += (_, _) => { _isDirty = true; ApplyFilter(_currentFilter); };
        _sidebar.PlaylistItems.CollectionChanged += (_, _) => { _isDirty = true; ApplyFilter(_currentFilter); };
        // ...and when a playlist's name, songs or dates change in place (a rename or Edit
        // Playlist in the sidebar, songs added): the tile takes its sorted place, or leaves a search.
        _sidebar.PlaylistRowsChanged += (_, _) => ApplyFilter(_currentFilter);
        // Settings is a sheet over this page: the top bar's Sort label follows a language switch.
        Localization.Loc.Instance.CultureChanged += (_, _) => OnPropertyChanged(nameof(SortLabel));
        // One order for the page, the Add to Playlist dialog and the sidebar (GitHub #285).
        _sortMode = _sidebar.PlaylistsSortMode;
        _sidebar.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SidebarViewModel.PlaylistsSortMode)) SortMode = _sidebar.PlaylistsSortMode;
        };
    }

    public void Refresh()
    {
        if (!_isDirty && FilteredPlaylists.Count > 0)
            return;
        _isDirty = false;

        OnPropertyChanged(nameof(Playlists));
        ApplyFilter(_currentFilter);
    }

    // ── Sort ────────────────────────────────────────────────────────────────
    // Playlist carries CreatedAt, ModifiedAt and TrackIds.Count, and every sibling grid
    // has sorting, but this tab only ever showed whatever order the sidebar happened to
    // build. GitHub #285: the choice is the sidebar's PlaylistsSortMode (saved in Settings),
    // shared with the Add to Playlist dialog and the sidebar.

    /// <summary>"default" (the user's own order), "name", "created", "modified" or "tracks"
    /// (PlaylistOrder).</summary>
    [ObservableProperty] private string _sortMode = PlaylistOrder.Default;

    public string SortLabel => PlaylistOrder.Label(SortMode);

    partial void OnSortModeChanged(string value)
    {
        _sidebar.PlaylistsSortMode = PlaylistOrder.Normalize(value);
        OnPropertyChanged(nameof(SortLabel));
        ApplyFilter(_currentFilter);
    }

    [RelayCommand]
    private void SetSort(string mode) => SortMode = PlaylistOrder.Normalize(mode);

    public void ApplyFilter(string query)
    {
        if (SearchText != query)
            SearchText = query;

        _currentFilter = query;

        var filtered = PlaylistItems.AsEnumerable();
        if (!string.IsNullOrWhiteSpace(query))
        {
            filtered = filtered.Where(p =>
                p.Label.Contains(query, StringComparison.OrdinalIgnoreCase));
        }

        // Track count = the count the tile shows: a smart playlist keeps no ids, and ids under
        // a hidden folder do not show (PlaylistOrder sorts rows by TrackCount).
        filtered = PlaylistOrder.Sort(filtered, SortMode, PlaylistOrder.Lookup(Playlists));

        // Sync the collection in place instead of Clear+refill — the same reason
        // RebuildSidebarRows does. Navigating to the Playlists section calls
        // ApplyFilter("") directly (MainWindowViewModel, "Clear it directly here"), and a
        // Clear raises a Reset that drops EVERY tile's container. The rebuilt CachedImages
        // start at Source = null and only repaint once the cache hit lands, so the whole
        // grid of artwork blinked on every click of the section. When the result is
        // unchanged this loop mutates nothing at all, so the containers — and their
        // already-decoded covers — survive untouched.
        var desired = filtered.ToList();
        for (int i = 0; i < desired.Count; i++)
        {
            var at = FilteredPlaylists.IndexOf(desired[i]);
            if (at == i) continue;
            if (at > i) FilteredPlaylists.Move(at, i);
            else FilteredPlaylists.Insert(i, desired[i]);
        }
        while (FilteredPlaylists.Count > desired.Count)
            FilteredPlaylists.RemoveAt(FilteredPlaylists.Count - 1);

        ShowNoPlaylists = PlaylistItems.Count == 0;
        ShowNoResults = PlaylistItems.Count > 0 && FilteredPlaylists.Count == 0;
    }

    private Playlist? ResolvePlaylist(PlaylistNavItem item)
        => Playlists.FirstOrDefault(p => p.Id == item.PlaylistId);

    /// <summary>Pins/unpins the playlist at the top of the sidebar.</summary>
    [RelayCommand]
    private async Task TogglePin(PlaylistNavItem item)
    {
        if (item.PlaylistId is not Guid id) return;
        await _sidebar.TogglePinAsync(id);
    }

    [RelayCommand]
    private void OpenPlaylist(PlaylistNavItem item)
    {
        var playlist = ResolvePlaylist(item);
        if (playlist != null) PlaylistOpened?.Invoke(this, playlist);
    }

    private List<Track> ResolvePlaylistTracks(Playlist playlist)
    {
        if (playlist.IsSmartPlaylist)
            return SmartPlaylistEvaluator.Evaluate(playlist, _library.Tracks);

        return playlist.TrackIds
            .Select(id => _library.GetTrackById(id))
            .Where(t => t != null && !_library.IsOffline(t.Id))
            .Cast<Track>()
            .ToList();
    }

    [RelayCommand]
    private void PlayPlaylist(PlaylistNavItem item)
    {
        var playlist = ResolvePlaylist(item);
        if (playlist == null) return;
        var tracks = ResolvePlaylistTracks(playlist);
        if (tracks.Count == 0) return;
        _player.WithSource(PlaySource.ForPlaylist(playlist)).PlayAll(tracks);
    }

    [RelayCommand]
    private void ShufflePlaylist(PlaylistNavItem item)
    {
        var playlist = ResolvePlaylist(item);
        if (playlist == null) return;
        var tracks = ResolvePlaylistTracks(playlist);
        if (tracks.Count == 0) return;
        _player.WithSource(PlaySource.ForPlaylist(playlist)).PlayShuffled(tracks);
    }

    [RelayCommand]
    private void PlayNextPlaylist(PlaylistNavItem item)
    {
        var playlist = ResolvePlaylist(item);
        if (playlist == null) return;
        var tracks = ResolvePlaylistTracks(playlist);
        if (tracks.Count == 0) return;
        _player.AddNextRange(tracks, playlist.Name);
    }

    [RelayCommand]
    private void AddPlaylistToQueue(PlaylistNavItem item)
    {
        var playlist = ResolvePlaylist(item);
        if (playlist == null) return;
        var tracks = ResolvePlaylistTracks(playlist);
        _player.AddRangeToQueue(tracks, playlist.Name);
    }

    [RelayCommand]
    private async Task EditPlaylist(PlaylistNavItem item)
    {
        var playlist = ResolvePlaylist(item);
        if (playlist == null) return;
        await _sidebar.EditPlaylistAsync(playlist);
        ApplyFilter(_currentFilter);
    }

    [RelayCommand]
    private async Task CreateSmartPlaylist()
    {
        await _sidebar.CreateSmartPlaylistAsync();
    }

    [RelayCommand]
    private async Task ImportPlaylist()
    {
        await MetadataHelper.OpenPlaylistImportDialog();
    }

    /// <summary>New ▸ Playlist from a Genre or Artist: all its songs, or a mix.</summary>
    [RelayCommand]
    private Task QuickPlaylist() => MetadataHelper.OpenQuickPlaylistDialog();

    [RelayCommand]
    private async Task ExportPlaylist(PlaylistNavItem item)
    {
        var playlist = ResolvePlaylist(item);
        if (playlist == null) return;
        await Helpers.PlaylistExporter.ExportAsync(playlist.Name, ResolvePlaylistTracks(playlist));
    }

    [RelayCommand]
    private async Task DeletePlaylist(PlaylistNavItem item)
    {
        if (item.PlaylistId == null) return;
        var confirmed = await Views.ConfirmationDialog.ShowAsync(Localization.Loc.T("Playlist.DeleteConfirm", item.Label));
        if (!confirmed) return;
        await _sidebar.DeletePlaylistAsync(item.PlaylistId.Value);
        OnPropertyChanged(nameof(Playlists));
        ApplyFilter(_currentFilter);
    }

    [RelayCommand]
    private async Task SetCoverArt(PlaylistNavItem item)
    {
        var playlist = ResolvePlaylist(item);
        if (playlist == null) return;

        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop
            || desktop.MainWindow == null) return;

        var topLevel = TopLevel.GetTopLevel(desktop.MainWindow);
        if (topLevel == null) return;

        var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Noctis.Localization.Loc.T("Picker.SelectCoverArt"),
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType(Noctis.Localization.Loc.T("Picker.Images")) { Patterns = new[] { "*.jpg", "*.jpeg", "*.png" } }
            }
        });

        if (files.Count == 0) return;

        // Wrapped: this is an [RelayCommand] async Task, so the generated
        // AsyncRelayCommand rethrows on the sync context — a locked or read-only
        // destination, a full disk, or a source on a disconnected network share
        // terminated the app. (The sibling ExportPlaylist already guards its IO.)
        try
        {
            // Copy to app data covers directory
            var coversDir = Path.Combine(Helpers.AppPaths.DataRoot, "playlist_covers");
            Directory.CreateDirectory(coversDir);

            var ext = Path.GetExtension(files[0].Name);
            var destPath = Path.Combine(coversDir, $"{playlist.Id}{ext}");

            // Drop any previous cover with a different extension — replacing a .png with
            // a .jpg wrote the new file and orphaned the old one forever, since
            // RemoveCoverArt only deletes the path currently recorded.
            foreach (var stale in Directory.EnumerateFiles(coversDir, $"{playlist.Id}*"))
            {
                if (!string.Equals(stale, destPath, StringComparison.OrdinalIgnoreCase))
                    try { File.Delete(stale); } catch { }
            }

            await using (var srcStream = await files[0].OpenReadAsync())
            await using (var destStream = File.Create(destPath))
            {
                await srcStream.CopyToAsync(destStream);
            }

            playlist.CoverArtPath = destPath;
            playlist.ModifiedAt = DateTime.UtcNow;
            await _persistence.SavePlaylistsAsync(_sidebar.Playlists.ToList());
            ApplyFilter(_currentFilter);
        }
        catch (Exception ex)
        {
            DebugLogger.Error(DebugLogger.Category.UI, "Playlist.SetCoverArt", ex.Message);
            DebugLog.Write("Playlists", $"Could not set cover art: {ex.Message}");
        }
    }

    [RelayCommand]
    private async Task RemoveCoverArt(PlaylistNavItem item)
    {
        var playlist = ResolvePlaylist(item);
        if (playlist == null) return;
        if (string.IsNullOrEmpty(playlist.CoverArtPath)) return;

        // Delete the file if it exists in our covers directory
        if (File.Exists(playlist.CoverArtPath))
        {
            try { File.Delete(playlist.CoverArtPath); } catch { /* non-fatal */ }
        }

        playlist.CoverArtPath = null;
        playlist.ModifiedAt = DateTime.UtcNow;
        await _persistence.SavePlaylistsAsync(_sidebar.Playlists.ToList());
        ApplyFilter(_currentFilter);
    }
}
