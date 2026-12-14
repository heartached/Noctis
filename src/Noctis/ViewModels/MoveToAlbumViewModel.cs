using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;
using Noctis.Views;

namespace Noctis.ViewModels;

/// <summary>Where the songs go: an existing album's name and album artist, or a new album's.</summary>
public sealed record MoveToAlbumTarget(string Album, string AlbumArtist, bool IsNew);

/// <summary>
/// GitHub #239 "Move to Album": pick an existing album (searchable list with covers) or name a
/// new one, then Move. The host does the work through <see cref="Confirmed"/>; see
/// <see cref="MoveToAlbumFlow"/>.
/// </summary>
public partial class MoveToAlbumViewModel : ViewModelBase
{
    /// <summary>At most this many rows are listed; the search box narrows the rest.</summary>
    internal const int MaxRows = 200;

    private readonly List<MoveToAlbumRow> _all;
    private bool _done;

    public IReadOnlyList<Track> Tracks { get; }

    [ObservableProperty] private string _searchText = string.Empty;
    [ObservableProperty] private IReadOnlyList<MoveToAlbumRow> _rows = Array.Empty<MoveToAlbumRow>();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConfirmText))]
    [NotifyCanExecuteChangedFor(nameof(MoveCommand))]
    private MoveToAlbumRow? _selectedRow;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConfirmText), nameof(TitleText))]
    [NotifyCanExecuteChangedFor(nameof(MoveCommand))]
    private bool _isCreatingNew;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConfirmText))]
    [NotifyCanExecuteChangedFor(nameof(MoveCommand))]
    private string _newAlbumName = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(MoveCommand))]
    private string _newAlbumArtist = string.Empty;

    public bool HasRows => Rows.Count > 0;

    public string TitleText => IsCreatingNew ? Loc.T("MoveToAlbum.NewTitle") : Loc.T("MoveToAlbum.Title");

    /// <summary>The song's title for one song, else "3 songs".</summary>
    public string SubtitleText => Tracks.Count == 1 ? Tracks[0].Title : Loc.T("MoveToAlbum.SongCount", Tracks.Count);

    /// <summary>"1 song" or "3 songs".</summary>
    internal static string SongCountText(int count) =>
        count == 1 ? Loc.T("StudioPicker.OneSong") : Loc.T("MoveToAlbum.SongCount", count);

    /// <summary>What Move will do, files included (the move changes the files' tags).</summary>
    public string ConfirmText
    {
        get
        {
            if (IsCreatingNew)
                return Track.IsRealAlbumName(NewAlbumName)
                    ? Loc.T("MoveToAlbum.ConfirmNew", Tracks.Count, NewAlbumName.Trim(), SongCountText(Tracks.Count))
                    : Loc.T("MoveToAlbum.NewHint");
            return SelectedRow is { } row
                ? Loc.T("MoveToAlbum.ConfirmExisting", Tracks.Count, row.Name, SongCountText(Tracks.Count))
                : Loc.T("MoveToAlbum.PickHint");
        }
    }

    /// <summary>Fires once with the chosen album when the user presses Move.</summary>
    public event EventHandler<MoveToAlbumTarget>? Confirmed;

    /// <summary>Fires when the dialog should close.</summary>
    public event EventHandler? CloseRequested;

    public MoveToAlbumViewModel(IReadOnlyList<Track> tracks, IEnumerable<Album> albums)
    {
        Tracks = tracks;
        var from = tracks.Select(t => t.AlbumId).ToHashSet();
        _all = albums
            .Where(IsTarget)
            .Select(a => new MoveToAlbumRow(a, isCurrent: from.Count == 1 && from.Contains(a.Id)))
            .OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(r => r.Artist, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        NewAlbumArtist = AlbumGrouping.SuggestGroupTarget(tracks).AlbumArtist;
        ApplyFilter();
    }

    /// <summary>An album songs can be moved into: one with songs and a real name, not the
    /// Unknown Album bucket. Also where the album page offers Add Songs (GitHub #282).</summary>
    internal static bool IsTarget(Album? album) =>
        album is { Tracks.Count: > 0 } && Track.IsRealAlbumName(album.Name) && album.Id != Track.UnknownAlbumBucketId;

    partial void OnSearchTextChanged(string value) => ApplyFilter();

    partial void OnRowsChanged(IReadOnlyList<MoveToAlbumRow> value) => OnPropertyChanged(nameof(HasRows));

    private void ApplyFilter()
    {
        var words = (SearchText ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        Rows = _all
            .Where(r => words.All(w => r.Name.Contains(w, StringComparison.CurrentCultureIgnoreCase)
                                       || r.Artist.Contains(w, StringComparison.CurrentCultureIgnoreCase)))
            .Take(MaxRows)
            .ToList();
        if (SelectedRow != null && !Rows.Contains(SelectedRow)) SelectAlbum(null);
    }

    [RelayCommand]
    private void SelectAlbum(MoveToAlbumRow? row)
    {
        if (_done || row is { IsCurrent: true }) return;
        if (SelectedRow != null) SelectedRow.IsSelected = false;
        SelectedRow = row;
        if (row != null) row.IsSelected = true;
    }

    [RelayCommand]
    private void ShowCreate()
    {
        if (_done) return;
        IsCreatingNew = true;
    }

    [RelayCommand]
    private void CancelCreate()
    {
        if (_done) return;
        IsCreatingNew = false;
    }

    private bool CanMove() => IsCreatingNew
        ? Track.IsRealAlbumName(NewAlbumName) && !string.IsNullOrWhiteSpace(NewAlbumArtist)
        : SelectedRow != null;

    [RelayCommand(CanExecute = nameof(CanMove))]
    private void Move()
    {
        if (_done || !CanMove()) return; // Execute() does not ask CanExecute (Enter in a field)
        _done = true;
        var target = IsCreatingNew
            ? new MoveToAlbumTarget(NewAlbumName.Trim(), NewAlbumArtist.Trim(), IsNew: true)
            : new MoveToAlbumTarget(SelectedRow!.TargetAlbum, SelectedRow.TargetAlbumArtist, IsNew: false);
        Confirmed?.Invoke(this, target);
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void Cancel() => CloseRequested?.Invoke(this, EventArgs.Empty);
}

/// <summary>One album in the Move to Album list.</summary>
public sealed partial class MoveToAlbumRow : ObservableObject
{
    public MoveToAlbumRow(Album album, bool isCurrent)
    {
        Album = album;
        IsCurrent = isCurrent;
        (TargetAlbum, TargetAlbumArtist) = TargetOf(album);
    }

    /// <summary>The album name and album artist a move into <paramref name="album"/> writes: the
    /// songs' own spelling, from which the album's id is computed.</summary>
    internal static (string Album, string AlbumArtist) TargetOf(Album album)
    {
        var first = album.Tracks.FirstOrDefault();
        return (first?.Album is { } a && Track.IsRealAlbumName(a) ? a : album.Name,
            string.IsNullOrWhiteSpace(first?.AlbumArtist) ? album.Artist : first!.AlbumArtist);
    }

    public Album Album { get; }
    public string Name => Album.Name;
    public string Artist => Album.Artist;
    public string? CoverPath => Album.ArtworkPath;
    public bool HasCover => !string.IsNullOrEmpty(Album.ArtworkPath);
    internal string TargetAlbum { get; }
    internal string TargetAlbumArtist { get; }

    /// <summary>Every song is on this album already: muted, not pickable.</summary>
    public bool IsCurrent { get; }

    [ObservableProperty] private bool _isSelected;

    /// <summary>"Artist · 12 songs" (+ "· Current album").</summary>
    public string SubtitleText
    {
        get
        {
            var text = $"{Artist} · {MoveToAlbumViewModel.SongCountText(Album.Tracks.Count)}";
            return IsCurrent ? $"{text} · {Loc.T("MoveToAlbum.CurrentAlbum")}" : text;
        }
    }
}

/// <summary>
/// GitHub #239: Move to Album from any song menu: the dialog, then the move (the files' tags are
/// written by <see cref="ILibraryService.MoveToAlbumAsync"/>), then a notice listing the files
/// that could not be written, as Group into One Album does.
/// </summary>
public static class MoveToAlbumFlow
{
    /// <param name="showDialog">Shows the dialog until it closes (tests pass their own).</param>
    /// <param name="showNotice">Shows the not-written notice (tests pass their own).</param>
    /// <returns>The move's result, or null when nothing was moved (cancelled, no songs).</returns>
    public static async Task<AlbumGroupResult?> RunAsync(IReadOnlyList<Track> tracks, ILibraryService library,
        Func<MoveToAlbumViewModel, Task> showDialog,
        Func<ConfirmationRequest, Task<ConfirmationResult>> showNotice)
    {
        var songs = tracks?.Where(t => t != null).Distinct().ToList() ?? new List<Track>();
        if (songs.Count == 0) return null;
        var vm = new MoveToAlbumViewModel(songs, library.Albums);
        MoveToAlbumTarget? target = null;
        vm.Confirmed += (_, t) => target = t;
        await showDialog(vm);
        if (target is null) return null;

        return await MoveAsync(songs, target, library, showNotice, Loc.T("MoveToAlbum.Title"));
    }

    /// <summary>
    /// The move itself, shared by Move to Album and the album page's Add Songs (GitHub #282):
    /// <see cref="ILibraryService.MoveToAlbumAsync"/> (files' album tags, re-key, covers, rebuild,
    /// save, LibraryUpdated; an album left without songs is gone with the rebuild), then the
    /// notice listing the files that could not be written, titled <paramref name="title"/>.
    /// </summary>
    internal static async Task<AlbumGroupResult> MoveAsync(IReadOnlyList<Track> songs, MoveToAlbumTarget target,
        ILibraryService library, Func<ConfirmationRequest, Task<ConfirmationResult>> showNotice, string title)
    {
        var result = await library.MoveToAlbumAsync(songs, target.Album, target.AlbumArtist);
        if (result.UnwrittenFiles.Count > 0)
            await showNotice(new ConfirmationRequest(
                Loc.T("MoveToAlbum.NotWritten", result.UnwrittenFiles.Count), title,
                Details: result.UnwrittenFiles.Take(8).ToList(), InfoOnly: true));
        return result;
    }
}

/// <summary>
/// GitHub #282 "Add Songs" on the album page: the Add Songs picker in its album form
/// (<see cref="AddSongsDialogViewModel"/>: suggested songs with similar names, search, ticks),
/// then the picked songs move into the album by Move to Album's own path
/// (<see cref="MoveToAlbumFlow.MoveAsync"/>): same tags written, same notice, and the albums
/// they leave go away once empty.
/// </summary>
public static class AddSongsToAlbumFlow
{
    /// <summary>Where the album page offers Add Songs: where Move to Album could move songs in.</summary>
    public static bool CanAddTo(Album? album) => MoveToAlbumViewModel.IsTarget(album);

    /// <param name="showDialog">Shows the picker until it closes (tests pass their own).</param>
    /// <param name="showNotice">Shows the not-written notice (tests pass their own).</param>
    /// <returns>The move's result, or null when nothing was added (cancelled, nothing ticked).</returns>
    public static async Task<AlbumGroupResult?> RunAsync(Album album, ILibraryService library,
        Func<AddSongsDialogViewModel, Task> showDialog,
        Func<ConfirmationRequest, Task<ConfirmationResult>> showNotice)
    {
        if (!CanAddTo(album)) return null;
        // A copy: the suggestion pass reads it off the UI thread while the library may rebuild.
        using var vm = new AddSongsDialogViewModel(library.Tracks.ToList(), album);
        IReadOnlyList<Track>? chosen = null;
        vm.SongsChosen += (_, t) => chosen = t;
        await showDialog(vm);
        vm.CancelWork();
        if (chosen is not { Count: > 0 }) return null;

        var (name, artist) = MoveToAlbumRow.TargetOf(album);
        return await MoveToAlbumFlow.MoveAsync(chosen, new MoveToAlbumTarget(name, artist, IsNew: false), library,
            showNotice, Loc.T("AlbumDetail.AddSongs"));
    }
}

/// <summary>
/// Discord (Halil, 12-13) "Link Songs" on the album page: the Add Songs picker in its link form,
/// then each picked song is linked to the album (<see cref="ILibraryService.LinkAlbumSongsAsync"/>):
/// it stays on its own release, as one file, and this album lists it too. No file changes. A
/// link made here names no place (0/0): the song stands where its own disc and number put it.
/// </summary>
public static class LinkSongsToAlbumFlow
{
    /// <summary>Where the album page offers Link Songs: where it offers Add Songs.</summary>
    public static bool CanLinkTo(Album? album) => AddSongsToAlbumFlow.CanAddTo(album);

    /// <param name="showDialog">Shows the picker until it closes (tests pass their own).</param>
    /// <returns>The linked songs, or null when nothing was linked (cancelled, nothing ticked).</returns>
    public static async Task<IReadOnlyList<Track>?> RunAsync(Album album, ILibraryService library,
        Func<AddSongsDialogViewModel, Task> showDialog)
    {
        if (!CanLinkTo(album)) return null;
        // A copy: the suggestion pass reads it off the UI thread while the library may rebuild.
        using var vm = new AddSongsDialogViewModel(library.Tracks.ToList(), album, link: true);
        IReadOnlyList<Track>? chosen = null;
        vm.SongsChosen += (_, t) => chosen = t;
        await showDialog(vm);
        vm.CancelWork();
        if (chosen is not { Count: > 0 }) return null;

        await library.LinkAlbumSongsAsync(chosen
            .Select(t => new AlbumSongLink { AlbumId = album.Id, TrackId = t.Id })
            .ToList());
        return chosen;
    }
}
