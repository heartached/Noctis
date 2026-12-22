using System.Collections.Specialized;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Noctis.Models;

namespace Noctis.ViewModels;

/// <summary>
/// ViewModel for the Cover Flow page. Browses the playback queue (Up Next: history, the
/// playing track, up next, in normal or shuffle order) or the library's albums (in the
/// Albums page's order), in one of three layouts.
/// </summary>
public partial class CoverFlowViewModel : ViewModelBase, IDisposable
{
    private readonly PlayerViewModel _player;
    private Action<string>? _viewArtistAction;
    private Action<Track>? _viewAlbumAction;
    private Action<Album>? _openAlbumAction;
    private Func<IReadOnlyList<Album>>? _albumsProvider;

    public void SetViewArtistAction(Action<string> action) => _viewArtistAction = action;
    public void SetViewAlbumAction(Action<Track> action) => _viewAlbumAction = action;
    /// <summary>Opens an album's page (the title link of an album card).</summary>
    public void SetOpenAlbumAction(Action<Album> action) => _openAlbumAction = action;
    /// <summary>The albums "Show: Albums" browses, in the Albums page's order. Read when the
    /// page opens, when the source switches and on <see cref="OnAlbumsChanged"/>; only the
    /// cards in reach of the centre ever touch an album, so a big library costs nothing more.</summary>
    public void SetAlbumsProvider(Func<IReadOnlyList<Album>> provider) => _albumsProvider = provider;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasItems))]
    private bool _hasQueue;

    /// <summary>What the page browses: the queue (default) or the library's albums. The View
    /// menu's Show row; MainWindowViewModel keeps it two-way with the persisted setting.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAlbumsSource))]
    [NotifyPropertyChangedFor(nameof(IsUpNextSource))]
    [NotifyPropertyChangedFor(nameof(HasItems))]
    private CoverFlowSource _source = CoverFlowSource.UpNext;

    public bool IsAlbumsSource => Source == CoverFlowSource.Albums;
    public bool IsUpNextSource => Source == CoverFlowSource.UpNext;

    /// <summary>The View menu's Show row: "UpNext" or "Albums".</summary>
    [RelayCommand]
    private void SetSource(string? name) => Source = CoverFlowSources.Parse(name);

    /// <summary>The albums of "Show: Albums" (empty for the queue).</summary>
    private IReadOnlyList<Album> _albums = Array.Empty<Album>();
    /// <summary>Index in <see cref="_albums"/> of the centred album.</summary>
    private int _albumIndex;

    /// <summary>Something to show: the queue, or at least one album.</summary>
    public bool HasItems => IsAlbumsSource ? _albums.Count > 0 : HasQueue;

    /// <summary>Which arrangement the page shows (Appearance → Cover Flow Layout; the View
    /// menu's Layout row). MainWindowViewModel keeps this two-way with the persisted setting.
    /// Defaults to the classic carousel.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCollageMode))]
    [NotifyPropertyChangedFor(nameof(IsCarouselMode))]
    [NotifyPropertyChangedFor(nameof(IsCascadeMode))]
    [NotifyPropertyChangedFor(nameof(ShowCarousel))]
    [NotifyPropertyChangedFor(nameof(ShowCascade))]
    [NotifyPropertyChangedFor(nameof(ShowCollage))]
    [NotifyPropertyChangedFor(nameof(LayoutLabel))]
    private CoverFlowLayout _layout = CoverFlowLayout.Carousel;

    public bool IsCollageMode => Layout == CoverFlowLayout.Collage;
    public bool IsCarouselMode => Layout == CoverFlowLayout.Carousel;
    public bool IsCascadeMode => Layout == CoverFlowLayout.Cascade;

    /// <summary>The classic row, with something to show.</summary>
    public bool ShowCarousel => IsCarouselMode && HasItems;
    /// <summary>Cascade pile + text column, with something to show.</summary>
    public bool ShowCascade => IsCascadeMode && HasItems;
    /// <summary>The collage, with something to show.</summary>
    public bool ShowCollage => IsCollageMode && HasItems;
    /// <summary>Nothing to show (an empty queue, or no albums), in any layout.</summary>
    public bool ShowEmptyState => !HasItems;
    /// <summary>The empty queue offers the albums instead (a button that switches the source).</summary>
    public bool ShowAlbumsHint => !HasItems && IsUpNextSource;

    partial void OnHasQueueChanged(bool value) => RaiseShowFlags();

    private void RaiseShowFlags()
    {
        OnPropertyChanged(nameof(ShowCarousel));
        OnPropertyChanged(nameof(ShowCascade));
        OnPropertyChanged(nameof(ShowCollage));
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(ShowAlbumsHint));
    }

    /// <summary>Top-bar pill segment: Carousel → Cascade → Collage → Carousel.</summary>
    [RelayCommand]
    private void ToggleCollageMode() => Layout = CoverFlowLayouts.Next(Layout);

    /// <summary>Top-bar layout dropdown: pick a layout by name ("Carousel" / "Cascade" / "Collage").</summary>
    [RelayCommand]
    private void SetLayout(string? name) => Layout = CoverFlowLayouts.Parse(name);

    /// <summary>Human label for the current layout (the dropdown's face).</summary>
    public string LayoutLabel => Noctis.Localization.Loc.T("Main." + Layout);

    public PlayerViewModel Player => _player;

    /// <summary>
    /// Raised after the slots are refreshed whenever the centred card changed. The argument
    /// is how many slots the row moved (+ toward up next / the next album), 0 when the new
    /// centre came from nowhere in the row (a fresh album, a direct play, another source):
    /// the view slides the cards for a non-zero step and snaps for zero.
    /// </summary>
    public event EventHandler<int>? CarouselShifted;

    /// <summary>Slots moved between two centre tracks, judged from the OLD row: the new
    /// centre is looked up among the old neighbours. Reference identity — the queue and
    /// history hold the very same Track instances.</summary>
    internal static int StepBetween(Track? oldCenter, Track? newCenter,
        Track? oldPrev1, Track? oldPrev2, Track? oldNext1, Track? oldNext2,
        Track? oldPrev3 = null, Track? oldPrev4 = null, Track? oldNext3 = null, Track? oldNext4 = null) =>
        StepBetween(oldCenter, newCenter,
            new[] { oldPrev1, oldPrev2, oldPrev3, oldPrev4 },
            new[] { oldNext1, oldNext2, oldNext3, oldNext4 });

    /// <summary><see cref="StepBetween(Track?, Track?, Track?, Track?, Track?, Track?, Track?, Track?, Track?, Track?)"/>
    /// over any number of slots: <paramref name="oldPrev"/>[k] / <paramref name="oldNext"/>[k]
    /// sat k + 1 slots from the old centre.</summary>
    internal static int StepBetween(Track? oldCenter, Track? newCenter,
        IReadOnlyList<Track?> oldPrev, IReadOnlyList<Track?> oldNext)
    {
        if (newCenter == null || ReferenceEquals(oldCenter, newCenter)) return 0;
        for (var k = 0; k < oldNext.Count; k++)
            if (ReferenceEquals(newCenter, oldNext[k])) return k + 1;
        for (var k = 0; k < oldPrev.Count; k++)
            if (ReferenceEquals(newCenter, oldPrev[k])) return -(k + 1);
        return 0;
    }

    /// <summary>Play the track <paramref name="offset"/> slots away from the playing one
    /// (+ = up next, − = history). Jumping into history re-queues what was skipped over so
    /// the order survives; 0 is a no-op.</summary>
    [RelayCommand]
    private void JumpTo(int offset)
    {
        if (offset > 0) _player.PlayFromUpNextAt(offset - 1);
        else if (offset < 0) _player.PlayFromHistoryAt(-offset - 1);
    }

    // ── Browsing (GitHub #152; every layout and both sources since 12-17) ─────
    // Wheel, drag, arrow keys and clicks on a side cover move the ROW, not the playback.
    // Up Next: BrowseOffset is how many slots the centred card sits from the playing track,
    // and with Repeat All the row runs round (past the last up-next track come the ones
    // this queue already played). Albums: the centred album's index in the album list.
    // Row holds the fifteen cards around the centre (the Classic row; Cascade shows −3..+3
    // of it), CollageRow the centre and the 31 after it (the Collage's tiles). A click on
    // the centred card plays it, or pauses when it is the one playing.

    /// <summary>Cards each side of the carousel's centre.</summary>
    public const int RowSideSlots = 7;

    /// <summary>Tiles of the Collage: the centred card and the ones after it.</summary>
    public const int CollageSlots = 32;

    /// <summary>The carousel row: slot −7..+7 at index slot + 7, around the browsed card.</summary>
    public CoverFlowRowSlot[] Row { get; } =
        Enumerable.Range(0, 2 * RowSideSlots + 1).Select(_ => new CoverFlowRowSlot()).ToArray();

    /// <summary>The Collage: [0] = the centred card, [k] = the card k places after it.</summary>
    public CoverFlowRowSlot[] CollageRow { get; } =
        Enumerable.Range(0, CollageSlots).Select(_ => new CoverFlowRowSlot()).ToArray();

    /// <summary>The centred card of every layout.</summary>
    public CoverFlowRowSlot FocusedSlot => Row[RowSideSlots];

    private int _browseOffset;

    /// <summary>Up Next: slots between the centred card and the playing track (+ = toward up
    /// next). 0 = the row follows playback. Always 0 for the albums.</summary>
    public int BrowseOffset
    {
        get => _browseOffset;
        private set
        {
            if (SetProperty(ref _browseOffset, value))
                OnPropertyChanged(nameof(IsBrowsing));
        }
    }

    public bool IsBrowsing => BrowseOffset != 0;

    /// <summary>Repeat All with a playing track and something to go round to.</summary>
    private bool Wraps(out int played, out int length)
    {
        played = _player.PlayedInThisQueueCount;
        length = played + 1 + _player.UpNext.Count;
        return _player.RepeatMode == RepeatMode.All && _player.CurrentTrack != null && length > 1;
    }

    /// <summary>Folds a position onto the Repeat All ring −<paramref name="played"/> ..
    /// <paramref name="length"/> − played − 1.</summary>
    internal static int Fold(int position, int played, int length)
    {
        var m = ((position + played) % length + length) % length;
        return m - played;
    }

    /// <summary>The track <paramref name="position"/> slots from the playing one (0 = playing,
    /// + = up next, − = history), or null past either end.</summary>
    private Track? TrackAt(int position)
    {
        if (position == 0) return _player.CurrentTrack;
        if (position > 0) return position <= _player.UpNext.Count ? _player.UpNext[position - 1] : null;
        return -position <= _player.History.Count ? _player.History[-position - 1] : null;
    }

    /// <summary>Move the row <paramref name="delta"/> cards (+ = toward up next / the next
    /// album) without touching playback. Stops at either end, or runs round with Repeat All.
    /// Returns whether the row moved.</summary>
    public bool BrowseBy(int delta)
    {
        if (delta == 0 || !HasItems) return false;
        if (IsAlbumsSource)
        {
            var index = Math.Clamp(_albumIndex + delta, 0, _albums.Count - 1);
            delta = index - _albumIndex;
            if (delta == 0) return false;
            _albumIndex = index;
            FillRow();
            CarouselShifted?.Invoke(this, delta);
            return true;
        }

        int target;
        if (Wraps(out var played, out var length))
        {
            target = Fold(BrowseOffset + delta, played, length);
        }
        else
        {
            target = Math.Clamp(BrowseOffset + delta, -_player.History.Count, _player.UpNext.Count);
            delta = target - BrowseOffset;
        }
        if (delta == 0) return false;
        BrowseOffset = target;
        FillRow();
        CarouselShifted?.Invoke(this, delta);
        return true;
    }

    /// <summary>Slide the row back so the playing track is centred again.</summary>
    [RelayCommand]
    private void ReturnToPlaying()
    {
        if (BrowseOffset == 0) return;
        var step = -BrowseOffset;
        BrowseOffset = 0;
        FillRow();
        CarouselShifted?.Invoke(this, step);
    }

    /// <summary>The centred card, clicked (or Enter / Space): plays it, or pauses (and
    /// resumes) when it is the one playing. An album plays from its first song, with the
    /// album as the play source, like the Albums page's tile button.</summary>
    [RelayCommand]
    private void PlayFocused()
    {
        if (FocusedSlot.Album is { } album)
        {
            if (album.IsCurrent) { _player.PlayPauseCommand.Execute(null); return; }
            var ordered = Helpers.AlbumTile.EditionOrder(album);
            if (ordered.Count == 0) return;
            _player.WithSource(PlaySource.ForAlbum(album)).PlayAll(ordered);
            return;
        }
        if (FocusedSlot.Track == null) return;
        if (FocusedSlot.IsPlaying) { _player.PlayPauseCommand.Execute(null); return; }
        JumpTo(BrowseOffset);
    }

    /// <summary>The centred card's title link: an album opens its page; the playing track
    /// opens its album (as it always did), a browsed one plays.</summary>
    [RelayCommand]
    private void ActivateFocused()
    {
        if (FocusedSlot.Album is { } album) _openAlbumAction?.Invoke(album);
        else if (FocusedSlot.IsPlaying) GoToAlbum();
        else PlayFocused();
    }

    /// <summary>The centred card's artist link.</summary>
    [RelayCommand]
    private void GoToFocusedArtist()
    {
        var artist = FocusedSlot.Track?.Artist ?? FocusedSlot.Album?.Artist;
        if (!string.IsNullOrWhiteSpace(artist))
            _viewArtistAction?.Invoke(artist);
    }

    /// <summary>The centred card's album: its page.</summary>
    [RelayCommand]
    private void GoToAlbum()
    {
        if (FocusedSlot.Album is { } album) _openAlbumAction?.Invoke(album);
        else if (FocusedSlot.Track is { } track) _viewAlbumAction?.Invoke(track);
    }

    /// <summary>Where the browsed track is after the queue changed: still centred if it is
    /// still in reach (the playing track first, then the copy nearest the old spot), else
    /// back on the playing track.</summary>
    private int RelocateBrowsed(Track? browsed, int oldOffset)
    {
        if (browsed == null || oldOffset == 0) return 0;
        if (ReferenceEquals(browsed, _player.CurrentTrack)) return 0;
        int lo, hi;
        if (Wraps(out var played, out _)) { lo = -played; hi = _player.UpNext.Count; }
        else { lo = -_player.History.Count; hi = _player.UpNext.Count; }
        var best = 0;
        var bestDistance = int.MaxValue;
        for (var p = lo; p <= hi; p++)
        {
            if (p == 0 || !ReferenceEquals(TrackAt(p), browsed)) continue;
            var d = Math.Abs(p - oldOffset);
            if (d < bestDistance) { bestDistance = d; best = p; }
        }
        return best;
    }

    /// <summary>Fill the cards around the centre. On the Repeat All ring a short queue shows
    /// each track once (no card repeats itself).</summary>
    private void FillRow()
    {
        if (IsAlbumsSource)
        {
            FillAlbumRow();
            return;
        }

        var wraps = Wraps(out var played, out var length);
        var left = wraps ? (length - 1) / 2 : RowSideSlots;
        var right = wraps ? length - 1 - left : RowSideSlots;
        for (var k = -RowSideSlots; k <= RowSideSlots; k++)
        {
            Track? track = null;
            var playing = false;
            if (k >= -left && k <= right)
            {
                var position = BrowseOffset + k;
                if (wraps) position = Fold(position, played, length);
                track = TrackAt(position);
                playing = position == 0 && track != null;
            }
            Row[k + RowSideSlots].Fill(track, null, playing, playing && k != 0);
        }

        var ahead = wraps ? Math.Min(CollageSlots - 1, length - 1) : CollageSlots - 1;
        for (var k = 0; k < CollageSlots; k++)
        {
            Track? track = null;
            var playing = false;
            if (k <= ahead)
            {
                var position = BrowseOffset + k;
                if (wraps) position = Fold(position, played, length);
                track = TrackAt(position);
                playing = position == 0 && track != null;
            }
            CollageRow[k].Fill(track, null, playing, playing && k != 0);
        }
    }

    /// <summary>The albums around <see cref="_albumIndex"/>: only these cards ever read an
    /// album, so the list's length does not matter.</summary>
    private void FillAlbumRow()
    {
        var count = _albums.Count;
        Album? At(int i) => i >= 0 && i < count ? _albums[i] : null;
        for (var k = -RowSideSlots; k <= RowSideSlots; k++)
        {
            var album = At(_albumIndex + k);
            var playing = album?.IsCurrent == true;
            Row[k + RowSideSlots].Fill(null, album, playing, playing && k != 0);
        }
        for (var k = 0; k < CollageSlots; k++)
        {
            var album = At(_albumIndex + k);
            var playing = album?.IsCurrent == true;
            CollageRow[k].Fill(null, album, playing, playing && k != 0);
        }
    }

    /// <summary>Where the album list starts: the playing album, else the first.</summary>
    private int IndexOfPlayingAlbum()
    {
        var current = _player.CurrentTrack;
        for (var i = 0; i < _albums.Count; i++)
            if (_albums[i].IsCurrent) return i;
        if (current != null && current.AlbumId != Guid.Empty)
            for (var i = 0; i < _albums.Count; i++)
                if (_albums[i].Id == current.AlbumId) return i;
        return 0;
    }

    /// <summary>Reads the album list again. <paramref name="keepFocus"/>: the centred album
    /// stays centred when it is still listed; otherwise the row starts at the playing album.</summary>
    private void LoadAlbums(bool keepFocus)
    {
        var focused = keepFocus ? FocusedSlot.Album : null;
        var hadItems = HasItems;
        _albums = _albumsProvider?.Invoke() ?? Array.Empty<Album>();
        var index = -1;
        if (focused != null)
            for (var i = 0; i < _albums.Count; i++)
                if (ReferenceEquals(_albums[i], focused)) { index = i; break; }
        _albumIndex = index >= 0 ? index : IndexOfPlayingAlbum();
        if (hadItems != HasItems)
        {
            OnPropertyChanged(nameof(HasItems));
            RaiseShowFlags();
        }
    }

    /// <summary>The Albums page's list changed (a sort, a filter, a library update).</summary>
    public void OnAlbumsChanged()
    {
        if (!_isActive || !IsAlbumsSource) return;
        var old = FocusedSlot.Album;
        LoadAlbums(keepFocus: true);
        FillRow();
        if (!ReferenceEquals(old, FocusedSlot.Album)) CarouselShifted?.Invoke(this, 0);
    }

    partial void OnSourceChanged(CoverFlowSource value)
    {
        BrowseOffset = 0;
        if (value == CoverFlowSource.Albums) LoadAlbums(keepFocus: false);
        else _albums = Array.Empty<Album>();
        RaiseShowFlags();
        FillRow();
        CarouselShifted?.Invoke(this, 0);
    }

    public CoverFlowViewModel(PlayerViewModel player)
    {
        _player = player;

        // Subscribe to queue/track changes
        _player.TrackStarted += OnTrackStarted;
        _player.PropertyChanged += OnPlayerPropertyChanged;
        _player.UpNext.CollectionChanged += OnQueueChanged;
        _player.History.CollectionChanged += OnQueueChanged;

        // Initialize from current state
        RefreshCarousel();
    }

    private void OnTrackStarted(object? sender, Track track)
    {
        Dispatcher.UIThread.Post(RefreshCarousel);
    }

    private void OnPlayerPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PlayerViewModel.CurrentTrack) or nameof(PlayerViewModel.State)
            or nameof(PlayerViewModel.RepeatMode))
        {
            Dispatcher.UIThread.Post(RefreshCarousel);
        }
    }

    /// <summary>
    /// Set by MainWindowViewModel when Cover Flow becomes (or stops being) the current
    /// view. This view-model is long-lived and subscribes in its constructor, so without
    /// the gate RefreshCarousel ran on every queue mutation while the user was on Songs or
    /// Settings. Per-track AddNext / AddToQueue and playlist "Play Next All" each raise one
    /// event per track.
    /// </summary>
    public bool IsActive
    {
        get => _isActive;
        set
        {
            if (_isActive == value) return;
            _isActive = value;
            // Catch up on anything missed while hidden; a page opened anew shows the
            // playing track (or album) centred, not where it was last browsed to.
            if (value)
            {
                BrowseOffset = 0;
                if (IsAlbumsSource) LoadAlbums(keepFocus: false);
                RefreshCarousel();
            }
        }
    }

    private bool _isActive;

    private void OnQueueChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (!_isActive) return;
        Dispatcher.UIThread.Post(RefreshCarousel);
    }

    private void RefreshCarousel()
    {
        HasQueue = _player.CurrentTrack != null || _player.UpNext.Count > 0;

        if (IsAlbumsSource)
        {
            // The album row stays where it was browsed; only the playing marks move.
            FillRow();
            return;
        }

        // Judge the slide BEFORE the slots move: the old row is still in place. The row
        // slides by how far its centred card moved (the playing track unless browsing).
        var oldFocused = FocusedSlot.Track;
        var oldPrev = new Track?[RowSideSlots];
        var oldNext = new Track?[RowSideSlots];
        for (var k = 0; k < RowSideSlots; k++)
        {
            oldPrev[k] = Row[RowSideSlots - 1 - k].Track;
            oldNext[k] = Row[RowSideSlots + 1 + k].Track;
        }
        BrowseOffset = RelocateBrowsed(oldFocused, BrowseOffset);

        FillRow();
        var newFocused = FocusedSlot.Track;
        if (!ReferenceEquals(oldFocused, newFocused))
            CarouselShifted?.Invoke(this, StepBetween(oldFocused, newFocused, oldPrev, oldNext));
    }

    public void Dispose()
    {
        _player.TrackStarted -= OnTrackStarted;
        _player.PropertyChanged -= OnPlayerPropertyChanged;
        _player.UpNext.CollectionChanged -= OnQueueChanged;
        _player.History.CollectionChanged -= OnQueueChanged;
    }
}

/// <summary>One card of Cover Flow: a queue track or a library album.</summary>
public partial class CoverFlowRowSlot : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasItem), nameof(ArtworkPath), nameof(Title), nameof(TitleDisplay),
        nameof(Artist), nameof(Subtitle), nameof(IsExplicit))]
    private Track? _track;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasItem), nameof(ArtworkPath), nameof(Title), nameof(TitleDisplay),
        nameof(Artist), nameof(Subtitle), nameof(IsExplicit))]
    private Album? _album;

    /// <summary>This card is the playing track (or the playing album).</summary>
    [ObservableProperty] private bool _isPlaying;

    /// <summary>The playing card off the centre (the row was browsed away): it carries the
    /// "now playing" mark so it can be found again.</summary>
    [ObservableProperty] private bool _isMarked;

    public bool HasItem => Track != null || Album != null;
    public string? ArtworkPath => Track != null ? Track.AlbumArtworkPath : Album?.ArtworkPath;
    public string Title => Track?.Title ?? Album?.Name ?? string.Empty;
    public string TitleDisplay => Track?.TitleDisplay ?? Album?.Name ?? string.Empty;
    public string Artist => Track?.ArtistDisplay ?? Album?.ArtistDisplay ?? string.Empty;
    /// <summary>The line under the artist: a track's album, an album's year.</summary>
    public string Subtitle => Track != null ? Track.Album ?? string.Empty
        : Album is { Year: > 0 } a ? a.Year.ToString(System.Globalization.CultureInfo.CurrentCulture) : string.Empty;
    public bool IsExplicit => Track?.IsExplicit ?? Album?.IsExplicit ?? false;

    internal void Fill(Track? track, Album? album, bool playing, bool marked)
    {
        // Clear the other kind first so a card never shows a track and an album at once.
        if (track == null) Track = null;
        if (album == null) Album = null;
        Track = track;
        Album = album;
        IsPlaying = playing;
        IsMarked = marked;
    }
}
