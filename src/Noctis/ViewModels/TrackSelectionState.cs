using CommunityToolkit.Mvvm.ComponentModel;
using Noctis.Models;
using Noctis.Services;

namespace Noctis.ViewModels;

/// <summary>
/// What a song list's floating selection bar shows (TrackSelectionBar): how many rows are
/// selected and whether the list is in checkbox mode (Discord, Mapletic 12-05: "Add Checkbox").
/// The view keeps the selection itself (by Track, so container recycling cannot move it) and
/// writes the count here; the Songs, album and playlist pages each own one.
/// </summary>
public sealed partial class TrackSelectionState : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CountText))]
    [NotifyPropertyChangedFor(nameof(IsBarShown))]
    [NotifyPropertyChangedFor(nameof(HasAny))]
    private int _count;

    /// <summary>Checkbox mode: checkboxes at the start of the rows, a click checks a row.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBarShown))]
    private bool _isCheckMode;

    /// <summary>The bar offers Remove: a normal playlist's page (a smart playlist's songs come
    /// from its rules, and the library pages have no "remove from here").</summary>
    [ObservableProperty] private bool _canRemove;

    /// <summary>The bar offers Add to Favorites. Off on the Artists page (GitHub #318): its rows
    /// are artists, and favoriting every song of theirs is not what an artist's star means.</summary>
    public bool CanFavorite { get; init; } = true;

    /// <summary>"3 selected", in the UI language.</summary>
    public string CountText => Localization.Loc.T("AddSongs.SelectedCount", Count);

    /// <summary>The bar is up in checkbox mode, or once two or more rows are selected: a
    /// single click selects one row (Discord, Luwi 12-04), and a bar on every click would
    /// cover the list for nothing.</summary>
    public bool IsBarShown => IsCheckMode || Count >= 2;

    /// <summary>The bar's actions have something to act on.</summary>
    public bool HasAny => Count > 0;

    /// <summary>The count text again after a language switch.</summary>
    public void Relabel() => OnPropertyChanged(nameof(CountText));
}

/// <summary>The actions of the selection bar, implemented by the page view models.</summary>
public interface ITrackSelectionActions
{
    TrackSelectionState Selection { get; }

    /// <summary>The Add to Playlist dialog (pick one or more playlists, or a new one).</summary>
    Task AddSelectionToPlaylistAsync(IReadOnlyList<Track> tracks);

    /// <summary>Play Next for the lot, in list order.</summary>
    void PlaySelectionNext(IReadOnlyList<Track> tracks);

    /// <summary>Adds them to Favorites (songs already there stay).</summary>
    Task AddSelectionToFavoritesAsync(IReadOnlyList<Track> tracks);

    /// <summary>Takes them out of this playlist (only where <see cref="TrackSelectionState.CanRemove"/>).</summary>
    Task RemoveSelectionAsync(IReadOnlyList<Track> tracks) => Task.CompletedTask;
}

/// <summary>The shared bodies of <see cref="ITrackSelectionActions"/>.</summary>
public static class TrackSelectionActions
{
    /// <summary>Favorites every song not yet in Favorites, in one save. The bar says "Add to
    /// Favorites", so unlike the menu's toggle it never takes a favorite out.</summary>
    public static async Task AddToFavoritesAsync(ILibraryService library, IReadOnlyList<Track> tracks)
    {
        var changed = tracks.Where(t => !t.IsFavorite).ToList();
        if (changed.Count == 0) return;
        foreach (var t in changed) t.IsFavorite = true;
        await library.SaveTrackUserStateAsync(changed);
        library.NotifyFavoritesChanged(changed);
    }

    public static Task AddToPlaylistAsync(SidebarViewModel sidebar, IReadOnlyList<Track> tracks) =>
        tracks.Count == 0 ? Task.CompletedTask : sidebar.OpenAddToPlaylistAsync(tracks.ToList());

    public static void PlayNext(PlayerViewModel player, IReadOnlyList<Track> tracks)
    {
        if (tracks.Count > 0) player.AddNextRange(tracks.ToList());
    }
}
