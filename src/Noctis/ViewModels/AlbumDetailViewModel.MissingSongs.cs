using System.Threading;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Noctis.Helpers;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;

namespace Noctis.ViewModels;

/// <summary>
/// Discord 12-15 (Otter): under the songs of a partly owned album, a quiet line "8 more songs
/// on this album" that unfolds into the songs the library lacks (number, title, length, album
/// order), dimmed, each with Add to Wishlist, and Add All to Wishlist. They are not tracks: they
/// live in their own list, so play, shuffle, selection, the song count, the queue and the phone
/// never see them. Settings › Album page › Songs not in your library switches it off
/// (Duckyvictus). Looked up after the page shows (<see cref="AlbumTracklistService"/>, cached 30
/// days), never for an album the tags show is complete, a compilation or a multi-disc set, and
/// with nothing fetched while Deezer is off under Metadata sources; <see cref="AlbumGapMatcher"/>
/// decides, and shows nothing when unsure. Nothing is downloaded or matched to any other source.
/// </summary>
public partial class AlbumDetailViewModel
{
    private AlbumTracklistService? _tracklists;
    private WishlistService? _missingWishlist;
    private Func<Guid, long?>? _pinnedDeezerId;
    private EventHandler? _missingWishlistChanged;
    private CancellationTokenSource _missingCts = new();
    private int _missingGeneration;
    private AlbumGapMatcher.Release? _missingRelease;

    /// <summary>The last lookup and comparison (tests await it; completed when idle).</summary>
    internal Task MissingSongsTask { get; private set; } = Task.CompletedTask;

    /// <summary>Why the last comparison showed nothing (tests, logs).</summary>
    internal AlbumGapMatcher.Verdict? MissingSongsVerdict { get; private set; }

    /// <summary>The songs the album has and the library does not, in album order.</summary>
    public BulkObservableCollection<MissingSongRow> MissingSongs { get; } = new();

    /// <summary>The line shows: songs found and the setting on.</summary>
    public bool HasMissingSongs => MissingSongs.Count > 0 && MissingSongsEnabled;

    /// <summary>Folded by default: a line, not a second track list.</summary>
    [ObservableProperty] private bool _isMissingSongsExpanded;

    public string MissingSongsHeader => Loc.Plural("AlbumDetail.MoreSongs", MissingSongs.Count);

    /// <summary>Add to Wishlist is offered (the Wishlist service is there).</summary>
    public bool CanWishlistMissingSongs => _missingWishlist != null;

    /// <summary>Add All to Wishlist shows while some row is not on the Wishlist yet.</summary>
    public bool CanAddAllMissingSongs => CanWishlistMissingSongs && MissingSongs.Any(r => !r.IsWishlisted);

    private bool MissingSongsEnabled => _settings?.AlbumShowMissingSongs ?? true;

    /// <summary>Deezer under Settings › Metadata sources: off, nothing is fetched.</summary>
    private bool MissingSongsMayFetch => _settings?.DeezerEnabled ?? true;

    /// <summary>Hands the page the lookup and the Wishlist (MainWindowViewModel; tests), then
    /// looks the album up once the page has painted.</summary>
    public void AttachMissingSongs(AlbumTracklistService? tracklists, WishlistService? wishlist, Func<Guid, long?>? pinnedDeezerId = null)
    {
        _tracklists = tracklists;
        _missingWishlist = wishlist;
        _pinnedDeezerId = pinnedDeezerId;
        if (_missingWishlist != null)
        {
            // Raised on the caller's thread (this page, the Wishlist page, the artist page).
            _missingWishlistChanged = (_, _) => Dispatcher.UIThread.Post(RefreshMissingWishlistFlags);
            _missingWishlist.Changed += _missingWishlistChanged;
        }
        Loc.Instance.CultureChanged += OnMissingSongsCultureChanged;
        OnPropertyChanged(nameof(CanWishlistMissingSongs));
        Dispatcher.UIThread.Post(RequestMissingSongs, DispatcherPriority.Background);
    }

    /// <summary>Looks up (or reads from the cache) and compares again: on open, after a library
    /// change, and when the setting or Deezer is switched on.</summary>
    internal void RequestMissingSongs()
    {
        var generation = ++_missingGeneration;
        if (_tracklists is not { } tracklists || !MissingSongsEnabled)
        {
            ShowMissingSongs(null, Array.Empty<AlbumGapMatcher.MissingSong>(), null);
            return;
        }
        var album = Album;
        var owned = album.EditionTracks.Select(t =>
        {
            var (disc, number) = album.PlaceOf(t);
            return new AlbumGapMatcher.OwnedSong(t.Title, number, disc, t.DiscCount, t.TrackCount, t.Duration, t.IsCompilation);
        }).ToList();
        if (AlbumGapMatcher.Precheck(album.Name, album.Artist, owned) is { } stop)
        {
            ShowMissingSongs(stop.Verdict, Array.Empty<AlbumGapMatcher.MissingSong>(), null);
            return;
        }
        if (FindLibraryArtist(album.Artist) is not { } artist)
        {
            ShowMissingSongs(AlbumGapMatcher.Verdict.NoTags, Array.Empty<AlbumGapMatcher.MissingSong>(), null);
            return;
        }

        var library = _library.Tracks.ToArray(); // a snapshot: read off the UI thread below
        var pinned = _pinnedDeezerId?.Invoke(artist.Id);
        var mayFetch = MissingSongsMayFetch;
        var ct = _missingCts.Token;
        MissingSongsTask = LoadMissingSongsAsync(tracklists, album, artist, pinned, mayFetch, owned, library, generation, ct);
    }

    private async Task LoadMissingSongsAsync(AlbumTracklistService tracklists, Album album, Artist artist, long? pinned, bool mayFetch,
        List<AlbumGapMatcher.OwnedSong> owned, Track[] library, int generation, CancellationToken ct)
    {
        try
        {
            var result = await Task.Run(async () =>
            {
                var lists = await tracklists.GetAsync(album.Id, artist.Id, artist.Name, pinned, album.Name, mayFetch, ct).ConfigureAwait(false);
                if (lists.Failed) return AlbumGapMatcher.Result.Of(AlbumGapMatcher.Verdict.NoMatch, "offline");
                // The artist's songs on other albums (a single, a live album): not shown as missing.
                var primary = Track.GetPrimaryArtist(album.Artist);
                var elsewhere = library
                    .Where(t => t.AlbumId != album.Id
                                && (string.Equals(Track.GetPrimaryArtist(t.AlbumArtist), primary, StringComparison.OrdinalIgnoreCase)
                                    || string.Equals(Track.GetPrimaryArtist(t.Artist), primary, StringComparison.OrdinalIgnoreCase)))
                    .Select(t => (string?)t.Title);
                return AlbumGapMatcher.Find(album.Name, album.Artist, owned, lists.Releases, elsewhere);
            }, ct);
            if (ct.IsCancellationRequested || generation != _missingGeneration) return;
            ShowMissingSongs(result.Verdict, result.Songs, result.Release);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            DebugLogger.Warn(DebugLogger.Category.UI, "Album.MissingSongs", ex.Message);
        }
    }

    /// <summary>The library artist the album is by: its whole credit, else the first name.</summary>
    private Artist? FindLibraryArtist(string credit)
    {
        var artists = _library.Artists;
        var whole = credit.Trim();
        var primary = Track.GetPrimaryArtist(credit).Trim();
        return artists.FirstOrDefault(a => string.Equals(a.Name.Trim(), whole, StringComparison.OrdinalIgnoreCase))
               ?? artists.FirstOrDefault(a => string.Equals(a.Name.Trim(), primary, StringComparison.OrdinalIgnoreCase));
    }

    private void ShowMissingSongs(AlbumGapMatcher.Verdict? verdict, IReadOnlyList<AlbumGapMatcher.MissingSong> songs, AlbumGapMatcher.Release? release)
    {
        MissingSongsVerdict = verdict;
        _missingRelease = release;
        var same = MissingSongs.Count == songs.Count
                   && MissingSongs.Zip(songs).All(p => p.First.Number == p.Second.Number && p.First.Title == p.Second.Title);
        if (!same)
        {
            var artist = Album.Artist;
            var albumName = Album.Name;
            MissingSongs.ReplaceAll(songs.Select(s => new MissingSongRow(s)
            {
                IsWishlisted = _missingWishlist?.ContainsSong(artist, s.Title, albumName) ?? false,
            }));
            if (MissingSongs.Count == 0) IsMissingSongsExpanded = false;
        }
        OnPropertyChanged(nameof(HasMissingSongs));
        OnPropertyChanged(nameof(MissingSongsHeader));
        OnPropertyChanged(nameof(CanAddAllMissingSongs));
    }

    private void RefreshMissingWishlistFlags()
    {
        if (_missingWishlist == null) return;
        foreach (var row in MissingSongs)
            row.IsWishlisted = _missingWishlist.ContainsSong(Album.Artist, row.Title, Album.Name);
        OnPropertyChanged(nameof(CanAddAllMissingSongs));
    }

    /// <summary>The settings this section follows changed (called from the settings handler).</summary>
    private void OnMissingSongsSettingChanged(string? property)
    {
        if (property == nameof(SettingsViewModel.AlbumShowMissingSongs))
        {
            if (!MissingSongsEnabled) CancelMissingSongs();
            RequestMissingSongs();
        }
        else if (property == nameof(SettingsViewModel.DeezerEnabled) && MissingSongsMayFetch && MissingSongs.Count == 0)
        {
            RequestMissingSongs();
        }
    }

    private void CancelMissingSongs()
    {
        _missingCts.Cancel();
        _missingCts.Dispose();
        _missingCts = new CancellationTokenSource();
    }

    [RelayCommand]
    private void ToggleMissingSongs() => IsMissingSongsExpanded = !IsMissingSongsExpanded;

    private WishlistItem WishlistItemFor(MissingSongRow row) => new()
    {
        Kind = "song",
        Artist = Album.Artist,
        Title = row.Title,
        Album = Album.Name,
        CoverUrl = _missingRelease?.CoverUrl ?? string.Empty,
    };

    /// <summary>A row's Add to / Remove from Wishlist; the pill above the player says which.</summary>
    [RelayCommand]
    private void ToggleMissingSongWishlist(MissingSongRow? row)
    {
        if (row == null || _missingWishlist == null) return;
        if (_missingWishlist.ContainsSong(Album.Artist, row.Title, Album.Name))
        {
            _missingWishlist.RemoveSong(Album.Artist, row.Title, Album.Name);
            _player.ShowToast(Loc.T("ArtistDetail.RemovedFromWishlist"), row.Title);
        }
        else
        {
            _missingWishlist.Add(WishlistItemFor(row));
            _player.ShowToast(Loc.T("ArtistDetail.AddedToWishlist"), row.Title);
        }
        RefreshMissingWishlistFlags();
    }

    /// <summary>Add All to Wishlist: every listed song not on it yet.</summary>
    [RelayCommand]
    private void AddAllMissingSongsToWishlist()
    {
        if (_missingWishlist == null) return;
        var added = 0;
        foreach (var row in MissingSongs.Where(r => !r.IsWishlisted).ToList())
            if (_missingWishlist.Add(WishlistItemFor(row))) added++;
        if (added > 0) _player.ShowToast(Loc.T("ArtistDetail.AddedToWishlist"), Loc.Plural("Count.Songs", added));
        RefreshMissingWishlistFlags();
    }

    private void OnMissingSongsCultureChanged(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(MissingSongsHeader));
        foreach (var row in MissingSongs) row.NotifyLanguageChanged();
    }

    private void DisposeMissingSongs()
    {
        Loc.Instance.CultureChanged -= OnMissingSongsCultureChanged;
        ++_missingGeneration;
        _missingCts.Cancel();
        if (_missingWishlist != null && _missingWishlistChanged != null) _missingWishlist.Changed -= _missingWishlistChanged;
        _missingWishlistChanged = null;
    }
}

/// <summary>One song of the album the library lacks: shown dimmed, never played.</summary>
public sealed partial class MissingSongRow : ObservableObject
{
    public MissingSongRow(AlbumGapMatcher.MissingSong song)
    {
        Number = song.Number;
        Title = song.Title;
        Duration = song.Duration;
        IsExplicit = song.Explicit;
    }

    public int Number { get; }
    public string Title { get; }
    public TimeSpan Duration { get; }
    public bool IsExplicit { get; }

    /// <summary>"3:31", as the song rows above write a length; empty when unknown.</summary>
    public string DurationText => Duration <= TimeSpan.Zero ? string.Empty
        : Duration.TotalHours >= 1 ? Duration.ToString(@"h\:mm\:ss") : Duration.ToString(@"m\:ss");

    /// <summary>On the Wishlist: the row's button shows a tick and removes it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WishlistTip))]
    private bool _isWishlisted;

    public string WishlistTip => Loc.T(IsWishlisted ? "ArtistDetail.RemoveFromWishlist" : "ArtistDetail.AddToWishlist");

    internal void NotifyLanguageChanged() => OnPropertyChanged(nameof(WishlistTip));
}
