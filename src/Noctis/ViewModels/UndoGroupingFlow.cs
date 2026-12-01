using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;
using Noctis.Views;

namespace Noctis.ViewModels;

/// <summary>
/// Undo Grouping from every album menu (Discord 12-01, Halil: "i tried every 3 dot menu"). It
/// was bound on the Albums page's tile menu only, so the album page's ⋯ menu and the album tiles
/// elsewhere never offered it. This is the one rule for when an album menu offers it
/// (<see cref="CanUndo(IEnumerable{Album})"/>) and the one flow it runs (<see cref="RunAsync"/>):
/// a confirmation naming how many songs go back to which albums, then
/// <see cref="ILibraryService.UndoAlbumGroupingAsync"/>, then a notice for files it could not
/// write. Songs grouped by builds before v1.7.4 have no record (<see cref="AlbumUndo"/>) and are
/// never offered it: their files already hold the grouped album, so nothing is left to put back.
/// </summary>
public static class UndoGroupingFlow
{
    /// <summary>Whether any of <paramref name="albums"/> holds a song a grouping changed that
    /// can still be put back (<see cref="AlbumUndo.Applies(Track)"/>).</summary>
    public static bool CanUndo(IEnumerable<Album?> albums) =>
        albums.Any(a => a?.Tracks is { Count: > 0 } tracks && tracks.Any(AlbumUndo.Applies));

    /// <inheritdoc cref="CanUndo(IEnumerable{Album})"/>
    public static bool CanUndo(Album? album) => album != null && CanUndo(new[] { album });

    /// <summary>The album menus' Undo Grouping command (parameter: the album), shown only when
    /// <see cref="CanUndo(Album)"/>; null otherwise, which hides the row.</summary>
    public static IAsyncRelayCommand<Album?>? CommandFor(Album? album) => CanUndo(album) ? Command : null;

    /// <summary>Album menus outside the Albums page (album page ⋯, Home, artist page, Favorites,
    /// More By, related albums): undoes the album's grouped songs.</summary>
    public static IAsyncRelayCommand<Album?> Command { get; } = new AsyncRelayCommand<Album?>(album =>
        album != null && App.Services?.GetService<ILibraryService>() is { } library
            ? RunAsync(new[] { album }, library, ConfirmationDialog.ShowAsync)
            : Task.CompletedTask);

    /// <summary>
    /// Asks, then puts the grouped songs of <paramref name="albums"/> back on the albums and tags
    /// they had before. Returns the library's result, or null when nothing was undone (no such
    /// songs, or cancelled).
    /// </summary>
    /// <param name="ask">Shows the confirmation and the not-written notice (tests pass their own).</param>
    public static async Task<AlbumGroupResult?> RunAsync(IEnumerable<Album?> albums, ILibraryService library,
        Func<ConfirmationRequest, Task<ConfirmationResult>> ask)
    {
        var tracks = AlbumUndo.UndoableSongs(albums.SelectMany(a => a?.Tracks ?? new()));
        if (tracks.Count == 0) return null;

        var before = tracks
            .Select(t => t.GroupUndo!.Before)
            .Select(b => $"{b.Album} — {b.AlbumArtist}")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var answer = await ask(new ConfirmationRequest(
            Loc.Plural("GroupAlbums.UndoConfirm", tracks.Count), Loc.T("GroupAlbums.Undo"),
            Details: before.Take(8).ToList(), ConfirmText: Loc.T("GroupAlbums.UndoButton")));
        if (!answer.Confirmed) return null;

        var result = await library.UndoAlbumGroupingAsync(tracks);
        if (result.UnwrittenFiles.Count > 0)
            await ask(new ConfirmationRequest(
                Loc.T("GroupAlbums.UndoNotWritten", result.UnwrittenFiles.Count), Loc.T("GroupAlbums.Undo"),
                Details: result.UnwrittenFiles.Take(8).ToList(), InfoOnly: true));
        return result;
    }
}
