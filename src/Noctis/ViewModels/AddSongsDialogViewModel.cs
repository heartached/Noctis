using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Noctis.Models;
using Noctis.Services;

namespace Noctis.ViewModels;

/// <summary>
/// Search-driven library picker for adding songs to a playlist. Results are populated
/// only while searching (and capped) so it stays responsive over large libraries.
/// GitHub #282: also the album page's Add Songs (the album constructor): suggested songs with
/// similar names first (<see cref="AlbumSongMatcher"/>), worked out and searched off the UI
/// thread; the album's own songs are never listed; the footer says the songs move.
/// Discord (Halil, 12-13): the album page's Link Songs is the same form with link set: the
/// songs stay where they are and the album lists them too (its title, button and footer say so).
/// </summary>
public partial class AddSongsDialogViewModel : ViewModelBase, IDisposable
{
    private const int MaxResults = 100;
    private const int ShuffledPickCount = 30;

    private readonly IReadOnlyList<Track> _library;
    private readonly HashSet<Guid> _alreadyInPlaylist;

    /// <summary>The album the songs go to (album form), else null (playlist form).</summary>
    private readonly Album? _album;
    /// <summary>The album's songs (its own and those it lists from another album): not offered.</summary>
    private readonly HashSet<Guid> _onAlbum = new();
    /// <summary>The suggested songs, best first, once worked out.</summary>
    private List<Track> _suggestions = new();
    private CancellationTokenSource? _suggestCts;
    private CancellationTokenSource? _albumSearchCts;

    private bool _suggestionsReady;
    private bool _searching;

    /// <summary>The album form: the list on screen (suggestions, or the search) is being worked out.</summary>
    public bool IsWorking => IsAlbumMode && (IsSearchBlank ? !_suggestionsReady : _searching);

    /// <summary>The latest suggestion or album search pass (tests await it).</summary>
    internal Task Pending { get; private set; } = Task.CompletedTask;

    /// <summary>The album form: adding moves the songs into this album.</summary>
    public bool IsAlbumMode => _album != null;

    /// <summary>The album form's link variant (Link Songs): the songs are linked, not moved.</summary>
    public bool IsLinkMode { get; }
    private readonly HashSet<Guid> _selected = new();

    /// <summary>
    /// Tick order, so Add() appends in the order the user chose rather than in library
    /// order — `_library.Where(t => _selected.Contains(t.Id))` yields library order, so
    /// deliberately ticking five songs in sequence produced an unrelated one.
    /// </summary>
    private readonly List<Guid> _selectionOrder = new();
    private List<Track> _shuffledPicks = new();

    /// <summary>Every track the current query matches, before the row cap is applied.</summary>
    private List<Track> _matches = new();

    [ObservableProperty] private string _searchText = string.Empty;
    [ObservableProperty] private int _selectedCount;

    public ObservableCollection<AddSongItem> Results { get; } = new();

    private readonly string? _playlistName;

    /// <summary>"Add songs to Road Trip" (plain "Add Songs" when the caller gave no name).</summary>
    public string Title => _album != null
        ? Localization.Loc.T(IsLinkMode ? "AlbumLinkSongs.TitleFor" : "AlbumAddSongs.TitleFor", _album.Name)
        : string.IsNullOrWhiteSpace(_playlistName)
            ? Localization.Loc.T("AddSongs.AddSongs")
            : Localization.Loc.T("AddSongs.TitleFor", _playlistName.Trim());

    /// <summary>How many of the library's songs the playlist already has (what its page lists).</summary>
    public int InPlaylistCount { get; }

    public string Subtitle => _album != null
        ? _album.EditionTracks.Count == 1
            ? Localization.Loc.T("AlbumAddSongs.AlbumOneSong")
            : Localization.Loc.T("AlbumAddSongs.AlbumSongCount", _album.EditionTracks.Count)
        : InPlaylistCount switch
        {
            0 => Localization.Loc.T("AddSongs.PlaylistEmpty"),
            1 => Localization.Loc.T("AddSongs.PlaylistOneSong"),
            _ => Localization.Loc.T("AddSongs.PlaylistSongCount", InPlaylistCount),
        };

    private bool IsSearchBlank => string.IsNullOrWhiteSpace(SearchText);

    /// <summary>True while the search box is empty and shuffled library picks are shown.</summary>
    public bool IsShuffleMode => !IsAlbumMode && IsSearchBlank && _shuffledPicks.Count > 0;
    /// <summary>The album form with an empty search box: the suggested songs are shown.</summary>
    public bool IsSuggestionMode => IsAlbumMode && IsSearchBlank && !IsWorking && _suggestions.Count > 0;
    /// <summary>The album form: the suggestions are still being worked out.</summary>
    public bool IsFindingSuggestions => IsAlbumMode && IsSearchBlank && IsWorking;
    /// <summary>The album form: no song has a similar name; the search box finds any.</summary>
    public bool ShowNoSuggestions => IsAlbumMode && IsSearchBlank && !IsWorking && _suggestions.Count == 0 && !IsLibraryEmpty;
    /// <summary>Nothing to suggest because every library song is already in the playlist.</summary>
    public bool ShowPrompt => !IsAlbumMode && IsSearchBlank && _shuffledPicks.Count == 0 && !IsLibraryEmpty;
    /// <summary>Nothing to suggest because the library has no songs (the prompt above said they
    /// were all in the playlist).</summary>
    public bool ShowEmptyLibrary => IsSearchBlank && IsLibraryEmpty;
    public bool IsLibraryEmpty => _library.Count == 0;
    public bool ShowNoResults => !IsSearchBlank && Results.Count == 0 && !IsWorking;
    public bool HasSelection => _selected.Count > 0;
    public string SelectionText => Localization.Loc.T("AddSongs.SelectedCount", _selected.Count);
    public string AddButtonText => _selected.Count == 0
        ? Localization.Loc.T("AddSongs.Add")
        : !IsAlbumMode
            ? Localization.Loc.T("AddSongs.AddCount", _selected.Count)
            : _selected.Count == 1
                ? Localization.Loc.T(IsLinkMode ? "AlbumLinkSongs.LinkOne" : "AlbumAddSongs.AddOne")
                : Localization.Loc.T(IsLinkMode ? "AlbumLinkSongs.LinkCount" : "AlbumAddSongs.AddCount", _selected.Count);

    /// <summary>The album form's line over the buttons: what adding does to the songs.</summary>
    public string FooterNote => !IsAlbumMode
        ? string.Empty
        : Localization.Loc.T(IsLinkMode ? "AlbumLinkSongs.LinkNote" : "AlbumAddSongs.MoveNote");

    /// <summary>
    /// How many tracks the query matches, ignoring the row cap. At most MaxResults rows
    /// are rendered, but every count the user reads — this notice, select-all, the Add
    /// button — speaks for the whole match set: 113 songs by one band rendered as
    /// "Add 100" with nothing saying 13 were missing, and read as a playlist limit.
    /// </summary>
    public int MatchCount => _matches.Count;
    public bool IsTruncated => _matches.Count > Results.Count;
    public string TruncationNotice => Localization.Loc.T("AddSongs.Showing", Results.Count, _matches.Count);

    /// <summary>Tracks the user can actually tick (ones already in the playlist can't).</summary>
    private IEnumerable<Track> SelectableMatches => _matches.Where(t => !_alreadyInPlaylist.Contains(t.Id));

    /// <summary>Drives the select-all button: hidden when there is nothing to tick.</summary>
    public bool HasSelectableResults => SelectableMatches.Any();
    public bool AreAllResultsSelected => HasSelectableResults && SelectableMatches.All(t => _selected.Contains(t.Id));

    /// <summary>Names the count only when it exceeds what is on screen — otherwise
    /// "Select all" already means the visible rows.</summary>
    public string SelectAllText => AreAllResultsSelected
        ? Localization.Loc.T("AddSongs.Clear")
        : IsTruncated
            ? Localization.Loc.T("AddSongs.SelectAllCount", SelectableMatches.Count())
            : Localization.Loc.T("AddSongs.SelectAll");

    /// <summary>Fires with the chosen tracks when the user confirms.</summary>
    public event EventHandler<IReadOnlyList<Track>>? SongsChosen;

    /// <summary>Fires when the dialog should close.</summary>
    public event EventHandler? CloseRequested;

    /// <summary>Set once Add has handed the songs over; a second Add while the dialog animates
    /// out does nothing.</summary>
    private bool _added;

    public AddSongsDialogViewModel(IReadOnlyList<Track> library, IEnumerable<Guid> alreadyInPlaylist, string? playlistName = null)
    {
        _library = library ?? Array.Empty<Track>();
        _alreadyInPlaylist = new HashSet<Guid>(alreadyInPlaylist ?? Enumerable.Empty<Guid>());
        _playlistName = playlistName;
        InPlaylistCount = _library.Where(t => _alreadyInPlaylist.Contains(t.Id)).Select(t => t.Id).Distinct().Count();
        BuildShuffledPicks();
        RefreshResults();
    }

    /// <summary>GitHub #282: the album page's Add Songs for <paramref name="album"/>; the
    /// suggestions are worked out at once, off the UI thread (<see cref="Pending"/>).</summary>
    /// <param name="link">Link Songs (Discord 12-13): the songs are to be linked, not moved.</param>
    public AddSongsDialogViewModel(IReadOnlyList<Track> library, Album album, bool link = false)
    {
        _library = library ?? Array.Empty<Track>();
        _album = album ?? throw new ArgumentNullException(nameof(album));
        IsLinkMode = link;
        _alreadyInPlaylist = new HashSet<Guid>();
        foreach (var t in album.Tracks) _onAlbum.Add(t.Id);
        foreach (var t in album.EditionTracks) _onAlbum.Add(t.Id);
        Pending = LoadSuggestionsAsync();
    }

    private async Task LoadSuggestionsAsync()
    {
        var cts = new CancellationTokenSource();
        _suggestCts = cts;
        RaiseListState();
        try
        {
            var album = _album!;
            var library = _library;
            var found = await Task.Run(() => AlbumSongMatcher.Suggest(album, library, ct: cts.Token), cts.Token);
            _suggestions = found.Select(s => s.Track).ToList();
        }
        catch (OperationCanceledException) { return; }
        if (cts.IsCancellationRequested) return;
        _suggestionsReady = true;
        if (IsSearchBlank)
        {
            _matches = _suggestions;
            ShowMatches();
        }
        else RaiseListState();
    }

    // The album form's search: the whole library minus the album's songs, off the UI thread
    // (a 50,000-song library must not stall typing); a newer pass cancels the older one.
    private async Task RefreshAlbumResultsAsync()
    {
        _albumSearchCts?.Cancel();
        _albumSearchCts = null;
        var query = (SearchText ?? string.Empty).Trim();
        if (query.Length == 0)
        {
            _searching = false;
            _matches = _suggestions;
            ShowMatches();
            return;
        }
        var cts = new CancellationTokenSource();
        _albumSearchCts = cts;
        _searching = true;
        RaiseListState();
        List<Track> found;
        try
        {
            var library = _library;
            var onAlbum = _onAlbum;
            var albumId = _album!.Id;
            found = await Task.Run(() =>
            {
                var parsed = Noctis.Helpers.SearchQuery.Parse(query);
                var list = new List<Track>();
                for (var i = 0; i < library.Count; i++)
                {
                    if ((i & 1023) == 0) cts.Token.ThrowIfCancellationRequested();
                    var t = library[i];
                    if (t != null && !onAlbum.Contains(t.Id) && t.AlbumId != albumId && parsed.Matches(t)) list.Add(t);
                }
                return list;
            }, cts.Token);
        }
        catch (OperationCanceledException) { return; }
        if (cts.IsCancellationRequested) return;
        _searching = false;
        _matches = found;
        ShowMatches();
    }

    /// <summary>Stops the suggestion and search passes (the dialog closed).</summary>
    public void CancelWork()
    {
        _searchDebounceCts?.Cancel();
        _suggestCts?.Cancel();
        _albumSearchCts?.Cancel();
    }

    public void Dispose() => CancelWork();

    // Debounced. RefreshResults filters the whole library on the UI thread, and
    // MatchesSearch normalizes title/artist/album per track, so a query scanned all
    // 50,000 tracks per keystroke while the user was still typing. Every other search
    // surface in the app already debounces (Songs/Albums/Artists 250ms, top bar 300ms).
    // The scan is now unconditional — reporting an exact match count rules out the
    // Take(MaxResults) short-circuit, which only helped broad queries anyway — so the
    // debounce carries the cost that the cap used to soften.
    private const int SearchDebounceMs = 250;
    private CancellationTokenSource? _searchDebounceCts;

    partial void OnSearchTextChanged(string value)
    {
        _searchDebounceCts?.Cancel();
        _searchDebounceCts?.Dispose();
        var cts = new CancellationTokenSource();
        _searchDebounceCts = cts;
        _ = DebouncedRefreshAsync(cts.Token);
    }

    private async Task DebouncedRefreshAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(SearchDebounceMs, token);
            if (token.IsCancellationRequested) return;
            if (IsAlbumMode)
            {
                Pending = RefreshAlbumResultsAsync();
                await Pending;
            }
            else RefreshResults();
        }
        catch (OperationCanceledException) { /* superseded by a newer keystroke */ }
    }

    /// <summary>Random library sample (tracks not already in the playlist), shown before any search.</summary>
    private void BuildShuffledPicks()
    {
        _shuffledPicks = _library
            .Where(t => !_alreadyInPlaylist.Contains(t.Id))
            .OrderBy(_ => Random.Shared.Next())
            .Take(ShuffledPickCount)
            .ToList();
    }

    [RelayCommand]
    private void Reshuffle()
    {
        BuildShuffledPicks();
        RefreshResults();
    }

    private void RefreshResults()
    {
        var query = (SearchText ?? string.Empty).Trim();
        _matches = query.Length > 0
            ? _library.Where(Noctis.Helpers.SearchQuery.Parse(query).Matches).ToList()
            : _shuffledPicks;
        ShowMatches();
    }

    // Puts the first rows of _matches on screen and refreshes everything that reads them.
    private void ShowMatches()
    {
        Results.Clear();
        foreach (var track in _matches.Take(MaxResults))
        {
            Results.Add(new AddSongItem(track, IsAlbumMode)
            {
                IsInPlaylist = _alreadyInPlaylist.Contains(track.Id),
                IsSelected = _selected.Contains(track.Id)
            });
        }
        RaiseListState();
    }

    private void RaiseListState()
    {
        OnPropertyChanged(nameof(IsWorking));
        OnPropertyChanged(nameof(IsSuggestionMode));
        OnPropertyChanged(nameof(IsFindingSuggestions));
        OnPropertyChanged(nameof(ShowNoSuggestions));
        OnPropertyChanged(nameof(IsShuffleMode));
        OnPropertyChanged(nameof(ShowPrompt));
        OnPropertyChanged(nameof(ShowEmptyLibrary));
        OnPropertyChanged(nameof(ShowNoResults));
        OnPropertyChanged(nameof(MatchCount));
        OnPropertyChanged(nameof(IsTruncated));
        OnPropertyChanged(nameof(TruncationNotice));
        OnPropertyChanged(nameof(HasSelectableResults));
        OnPropertyChanged(nameof(AreAllResultsSelected));
        OnPropertyChanged(nameof(SelectAllText));
    }

    [RelayCommand]
    private void ToggleSelect(AddSongItem? item)
    {
        if (item == null || item.IsInPlaylist) return;

        if (_selected.Add(item.Track.Id))
        {
            _selectionOrder.Add(item.Track.Id);
            item.IsSelected = true;
        }
        else
        {
            _selected.Remove(item.Track.Id);
            _selectionOrder.Remove(item.Track.Id);
            item.IsSelected = false;
        }

        RaiseSelectionChanged();
    }

    /// <summary>
    /// Ticks every track the query matches, or clears them when they are all already
    /// ticked. Scoped to the matches rather than the rendered rows — the row cap is a
    /// display budget, and stopping at it silently dropped the songs past row 100.
    /// The button names the count whenever the two differ, so the wider reach is never
    /// a surprise.
    /// </summary>
    [RelayCommand]
    private void ToggleSelectAll()
    {
        var selectable = SelectableMatches.ToList();
        if (selectable.Count == 0) return;

        if (selectable.All(t => _selected.Contains(t.Id)))
        {
            foreach (var track in selectable)
            {
                _selected.Remove(track.Id);
                _selectionOrder.Remove(track.Id);
            }
        }
        else
        {
            // Append in match order, keeping the tick-order contract Add() relies on.
            foreach (var track in selectable)
            {
                if (_selected.Add(track.Id))
                    _selectionOrder.Add(track.Id);
            }
        }

        foreach (var row in Results)
            row.IsSelected = _selected.Contains(row.Track.Id);

        RaiseSelectionChanged();
    }

    private void RaiseSelectionChanged()
    {
        SelectedCount = _selected.Count;
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(SelectionText));
        OnPropertyChanged(nameof(AddButtonText));
        OnPropertyChanged(nameof(AreAllResultsSelected));
        OnPropertyChanged(nameof(SelectAllText));
    }

    [RelayCommand]
    private void Add()
    {
        if (_added) return;
        if (_selected.Count > 0)
        {
            _added = true;
            // Projected in tick order (see _selectionOrder), not library order.
            var byId = _library.Where(t => _selected.Contains(t.Id))
                .GroupBy(t => t.Id)
                .ToDictionary(g => g.Key, g => g.First());

            var chosen = _selectionOrder
                .Where(byId.ContainsKey)
                .Select(id => byId[id])
                .ToList();

            SongsChosen?.Invoke(this, chosen);
        }
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void Cancel() => CloseRequested?.Invoke(this, EventArgs.Empty);
}

/// <summary>One row in the Add Songs picker.</summary>
public partial class AddSongItem : ObservableObject
{
    public AddSongItem(Track track) : this(track, showAlbum: false) { }

    /// <param name="showAlbum">The album form (GitHub #282): the row also names the album the
    /// song is on now, the one it would leave.</param>
    public AddSongItem(Track track, bool showAlbum)
    {
        Track = track;
        Detail = showAlbum && !string.IsNullOrWhiteSpace(track.Album)
            ? $"{track.ArtistDisplay} · {track.Album}"
            : track.ArtistDisplay;
    }

    public Track Track { get; }

    /// <summary>The row's second line: the artist, and in the album form "Artist · Album".</summary>
    public string Detail { get; }

    /// <summary>True when the track is already in the target playlist (tagged "In playlist", not tickable).</summary>
    public bool IsInPlaylist { get; set; }

    [ObservableProperty] private bool _isSelected;
}
